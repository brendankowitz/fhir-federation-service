using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;
using Ignixa.Federation.Shards.UnitTests.Http;

namespace Ignixa.Federation.Tests.Integration.Adapters;

/// <summary>
/// Two synthetic TLS owners that answer discovery, the admission probes and <c>Patient/p1</c> as the pinned prototype
/// backends do: east as the Ignixa profile, west as the Microsoft FHIR Server profile. Anything else gets a 599 unless
/// <see cref="Override"/> answers it.
/// </summary>
internal sealed class PrototypeOwners : IAsyncDisposable
{
    public PrototypeOwners()
    {
        East = new LoopbackFhirServer();
        try
        {
            West = new LoopbackFhirServer();
            East.Router = request => Answer(East, "east", request);
            West.Router = request => Answer(West, "west", request);
        }
        catch (Exception setup)
        {
            // No caller holds a pair whose constructor threw, so it releases what it had acquired.
            RigStart.ReleaseAfterFailedSetup(setup, West, East);
            throw;
        }
    }

    public LoopbackFhirServer East { get; }

    public LoopbackFhirServer West { get; }

    /// <summary>Gets or sets an answer that takes precedence over the default script; <see langword="null"/> falls back to it.</summary>
    public Func<LoopbackFhirServer, RecordedRequest, ScriptedResponse?>? Override { get; set; }

    /// <summary>East then west, each naming its pinned prototype profile, with managed identity for a synthetic resource.</summary>
    public IReadOnlyList<ShardOptions> ShardOptions() =>
        [Options("east", "k7q2", East, 0), Options("west", "p5w8", West, 1)];

    /// <summary>The owner's recorded prototype capability statement, exactly as embedded.</summary>
    public static string Metadata(string owner)
    {
        using Stream stream = typeof(PrototypeOwners).Assembly.GetManifestResourceStream($"Prototype.{owner}-metadata.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Builds the real router through the transport's existing test constructor, trusting only the loopback leaf, so
    /// nothing is added to the OS trust store and no identity service is contacted. The caller owns the result.
    /// </summary>
    public static MultiShardHttpClient CreateRouter(
        ShardRegistry registry,
        IShardCredentialProvider credentials,
        TimeSpan callTimeout,
        long maxResponseBytes,
        ShardRequestLimits limits,
        IShardTransferMeter? meter = null,
        IReadOnlyDictionary<string, ShardRequestLimits>? perShard = null)
    {
        // Shards exposes leaf trust only to its own tests. Reuse that existing seam, not a new production hook.
        ConstructorInfo constructor = typeof(MultiShardHttpClient).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(ShardRegistry), typeof(IShardCredentialProvider), typeof(TimeSpan), typeof(long),
                typeof(IReadOnlyDictionary<ShardId, ShardRequestLimits>), typeof(IShardTransferMeter), typeof(X509Certificate2)])!;
        return (MultiShardHttpClient)constructor.Invoke(
            [registry, credentials, callTimeout, maxResponseBytes,
                registry.Shards.ToDictionary(s => s.Id, s => perShard?.GetValueOrDefault(s.Id.Value) ?? limits), meter, LoopbackCertificate.Trust]);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await East.DisposeAsync();
        }
        finally
        {
            await West.DisposeAsync();
        }
    }

    private static ShardOptions Options(string id, string alias, LoopbackFhirServer server, int profile) =>
        new()
        {
            Id = id,
            Alias = alias,
            BaseUrl = server.BaseUrl,
            Profile = PrototypeBackendCatalog.Profiles[profile].Name,
            Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://synthetic.example" },
        };

    private ScriptedResponse? Answer(LoopbackFhirServer server, string owner, RecordedRequest request)
    {
        if (Override?.Invoke(server, request) is { } response)
        {
            return response;
        }

        return request.Target switch
        {
            "/fhir/metadata" => ScriptedResponse.Json(Metadata(owner)),
            "/fhir/Patient?_count=1" => ScriptedResponse.Json(Searchsets.Page(server.BaseUrl + "/Patient?_count=1")),
            "/fhir/Patient?ignixa-strict-probe=1&_count=1" => ScriptedResponse.Status(400),
            "/fhir/Patient?_sort=_lastUpdated&_count=1" => ScriptedResponse.Json(Searchsets.Page(
                server.BaseUrl + "/Patient?_sort=_lastUpdated&_count=1",
                server.BaseUrl + "/Patient?ct=next",
                null, Searchsets.Entry(Searchsets.Patient("a1", lastUpdated: "2026-01-01T00:00:00Z")))),
            "/fhir/Patient?ct=next" => ScriptedResponse.Json(Searchsets.Page(
                null, null, null, Searchsets.Entry(Searchsets.Patient("b1", lastUpdated: "2026-01-02T00:00:00Z")))),
            "/fhir/Patient/p1" => ScriptedResponse.Json(Searchsets.Patient("p1")),
            _ => null,
        };
    }
}
