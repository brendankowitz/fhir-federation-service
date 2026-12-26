using System.Text.Json.Nodes;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Identity;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// <c>Federation:Host:Roles</c> is read with the same shape rules as <c>WriteRoles</c>: an object of role names, each an
/// array of resource types, whose entries are single values at decimal indexes, with no role name of digits only. Any
/// other present shape fails startup naming only the path, instead of silently granting nothing or granting from a
/// misread shape. An absent section still grants nothing, as in v1.
/// </summary>
public sealed class ReadRolesSettingsTests : IDisposable
{
    private const string Invalid = "Federation:Host:Roles is missing or invalid.";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("read-roles-");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void AWellFormedSection_GrantsEachRoleItsTypes()
    {
        SearchHostSettings settings = SearchHostSettings.Read(File("""{"Federation.Reader":["Patient","Observation"],"Other.Reader":["Organization"]}""")).ShouldNotBeNull();

        settings.RoleGrants["Federation.Reader"].ShouldBe([ResourceType.Parse("Patient"), ResourceType.Parse("Observation")]);
        settings.RoleGrants["Other.Reader"].ShouldBe([ResourceType.Parse("Organization")]);
    }

    [Fact]
    public void AnAbsentSection_GrantsNothing_AsInV1()
    {
        SearchHostSettings.Read(File(roles: null)).ShouldNotBeNull().RoleGrants.ShouldBeEmpty();
    }

    /// <summary>A host with no <c>Roles</c> starts and is ready, and every read is refused: it grants nothing.</summary>
    [Fact]
    public async Task AHostWithoutRoles_StartsAndRefusesEveryRead()
    {
        using SearchHost host = SearchHost.Start(setup =>
        {
            foreach (string key in setup.Settings.Keys.Where(k => k.StartsWith("Federation:Host:Roles:", StringComparison.Ordinal)).ToArray())
            {
                setup.Settings.Remove(key);
            }
        });

        SearchResult result = await host.GetAsync("/Patient?name=Orchid");

        result.StatusCode.ShouldBe(System.Net.HttpStatusCode.Forbidden);
        host.Shards.Calls.ShouldBeEmpty();
    }

    /// <summary>Each shape a JSON settings file can express that is not an object of role arrays.</summary>
    [Theory]
    [InlineData("\"Patient\"")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("\"\"")]
    [InlineData("[[\"Patient\"]]")]
    [InlineData("{\"0\":[\"Patient\"]}")]
    [InlineData("{\"Federation.Reader\":{\"first\":\"Patient\"}}")]
    [InlineData("{\"Federation.Reader\":\"Patient\"}")]
    [InlineData("{\"Federation.Reader\":[]}")]
    [InlineData("{\"Federation.Reader\":null}")]
    [InlineData("{\"Federation.Reader\":[[\"Patient\"]]}")]
    [InlineData("{\"Federation.Reader\":[{\"type\":\"Patient\"}]}")]
    [InlineData("{\"Federation.Reader\":[\"Pat ient\"]}")]
    [InlineData("{\"Federation.Reader\":[\"Patient\",null]}")]
    [InlineData("{\"Federation.Reader\":{\"1\":\"Patient\",\"01\":\"Observation\"}}")]
    public void AFileWithAnotherShape_FailsStartup_PathOnly(string roles)
    {
        InvalidOperationException failure = Should.Throw<InvalidOperationException>(() => SearchHostSettings.Read(File(roles)));

        failure.Message.ShouldBe(Invalid);
    }

    /// <summary>Shapes only a provider with flat keys (environment variables, the command line) can express.</summary>
    [Theory]
    [InlineData("Federation:Host:Roles", "x", "Federation:Host:Roles:Federation.Reader:0", "Patient")]
    [InlineData("Federation:Host:Roles:Federation.Reader", "Patient", "Federation:Host:Roles:Federation.Reader:0", "Patient")]
    [InlineData("Federation:Host:Roles:Federation.Reader:0", "Patient", "Federation:Host:Roles:Federation.Reader:0:x", "y")]
    [InlineData("Federation:Host:Roles:Federation.Reader:0\u0000", "Patient", "Federation:Host:Roles:Federation.Reader:1", "Patient")]
    [InlineData("Federation:Host:Roles:Federation.Reader:\u0661", "Patient", "Federation:Host:Roles:Federation.Reader:1", "Patient")]
    [InlineData("Federation:Host:Roles:007:0", "Patient", "Federation:Host:Roles:Other.Reader:0", "Patient")]
    [InlineData("Federation:Host:Roles:Federation.Reader:1", "Patient", "Federation:Host:Roles:Federation.Reader:01", "Observation")]
    [InlineData("Federation:Host:Roles:Federation.Reader:0", "Patient", "Federation:Host:Roles:Federation.Reader:000", "Observation")]
    public void AFlatKeyShape_FailsStartup_PathOnly(string key, string value, string otherKey, string otherValue)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(HostSettings().Append(KeyValuePair.Create(key, (string?)value)).Append(KeyValuePair.Create(otherKey, (string?)otherValue)))
            .Build();

        InvalidOperationException failure = Should.Throw<InvalidOperationException>(() => SearchHostSettings.Read(configuration));

        failure.Message.ShouldBe(Invalid);
        failure.Message.ShouldNotContain("Patient");
    }

    [Fact]
    public void ZeroPaddedTypeIndexes_AreIndexes()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(HostSettings().Append(KeyValuePair.Create("Federation:Host:Roles:Federation.Reader:01", (string?)"Patient")))
            .Build();

        SearchHostSettings.Read(configuration).ShouldNotBeNull().RoleGrants["Federation.Reader"].ShouldBe([ResourceType.Parse("Patient")]);
    }

    private static IEnumerable<KeyValuePair<string, string?>> HostSettings() =>
    [
        KeyValuePair.Create("Federation:Host:PublicBaseUrl", (string?)"https://fhir.example.test/federation"),
        KeyValuePair.Create("Federation:Host:Authority", (string?)"https://login.example.test/tenant"),
        KeyValuePair.Create("Federation:Host:Issuer", (string?)"https://login.example.test/tenant/v2.0"),
        KeyValuePair.Create("Federation:Host:Audience", (string?)"api://federation"),
    ];

    // A settings file with the host's read settings and, unless null, Roles written as the given JSON.
    private IConfiguration File(string? roles)
    {
        var host = new JsonObject();
        foreach ((string key, string? value) in HostSettings())
        {
            host[key["Federation:Host:".Length..]] = value;
        }

        if (roles is not null)
        {
            host["Roles"] = JsonNode.Parse(roles);
        }

        string path = Path.Combine(_root.FullName, $"{Guid.NewGuid():N}.json");
        System.IO.File.WriteAllText(path, new JsonObject { ["Federation"] = new JsonObject { ["Host"] = host } }.ToJsonString());
        return new ConfigurationBuilder().AddJsonFile(path, optional: false, reloadOnChange: false).Build();
    }
}
