using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.Topology.Fixtures;

/// <summary>A shard's public identity: what a client sees, never which physical server answers.</summary>
/// <param name="ClientBase">The registered base in <see cref="OracleUrl"/> canonical form, tenant path included, ending with one '/'.</param>
/// <param name="Published">Whether the shard is public membership; an unpublished candidate only reserves its alias, base and ordinal.</param>
internal sealed record FixtureShard(string Id, string Alias, string ClientBase, int Ordinal, bool Published);

internal enum BackingRole
{
    /// <summary>The one backing a published shard's base reaches.</summary>
    Serving,

    /// <summary>A populated backing of an unpublished candidate, reachable only by a host that wrongly registers it.</summary>
    Staged,

    /// <summary>A replaced backing that keeps its bytes but is reachable by no base.</summary>
    Retained,
}

/// <summary>One physical server behind a shard. Its native base and epoch never appear in a public identity.</summary>
internal sealed record PhysicalBacking(string Id, string ShardId, string NativeBase, int Epoch, BackingRole Role);

/// <summary>A public, shard-qualified identity, written <c>shard:Type/id</c>.</summary>
internal sealed record ResourceKey(string Shard, string Type, string Id)
{
    /// <exception cref="FormatException">The text is not <c>shard:Type/id</c> with three non-empty parts.</exception>
    public static ResourceKey Parse(string text)
    {
        string[] shard = text.Split(':', 2);
        string[] typeId = shard.Length == 2 ? shard[1].Split('/') : [];
        return typeId is [{ Length: > 0 } type, { Length: > 0 } id] && shard[0].Length > 0
            ? new ResourceKey(shard[0], type, id)
            : throw new FormatException($"'{text}' is not a shard:Type/id key.");
    }

    public override string ToString() => $"{Shard}:{Type}/{Id}";
}

/// <summary>Names one physical row: the backing it is stored on, its type/id there and the exact version stored.</summary>
internal sealed record CopyLocator(string Backing, string Type, string Id, string VersionId)
{
    public override string ToString() => $"{Backing}:{Type}/{Id}@{VersionId}";
}

/// <summary>One stored row: the committed seed row it was written from (placeholder bases kept), its version, instant and placement unit.</summary>
internal sealed record PhysicalCopy(string Backing, SeedResource Seed, string VersionId, DateTimeOffset LastUpdated, string Unit)
{
    public string Type => Seed.Type;

    public string Id => Seed.Id;

    public CopyLocator Locator => new(Backing, Type, Id, VersionId);
}

/// <summary>
/// Explicit proof that <paramref name="Destination"/> was copied, at that version, from <paramref name="Source"/> by one
/// move. Nothing else maps a copy to its source: equal ids, versions or instants prove nothing.
/// </summary>
internal sealed record CopyReceipt(string MoveId, CopyLocator Destination, CopyLocator Source);

/// <summary>A public identity a move retired: never live again, even while its bytes remain on the old backing.</summary>
internal sealed record RetiredKey(ResourceKey Key, string MoveId);

/// <summary>
/// One fixed topology a case is judged against, for its whole walk: shards, the backing each publishes, placement units
/// and their owners, every physical row, copy receipts and retired keys. Expected answers are computed only over the
/// live projection (<see cref="IsLive"/>); every other row is staged, retained or retired.
/// </summary>
internal sealed class TopologySnapshot
{
    private readonly Dictionary<string, FixtureShard> _shards;
    private readonly Dictionary<string, PhysicalBacking> _backings;
    private readonly Dictionary<(string Backing, string Type, string Id), PhysicalCopy> _copies;
    private readonly Dictionary<CopyLocator, CopyReceipt> _receiptsByDestination;
    private readonly Dictionary<ResourceKey, RetiredKey> _retired;

    public TopologySnapshot(
        string generation,
        IReadOnlyList<FixtureShard> shards,
        IReadOnlyList<PhysicalBacking> backings,
        IReadOnlyDictionary<string, string> units,
        IReadOnlyList<PhysicalCopy> copies,
        IReadOnlyList<CopyReceipt> receipts,
        IReadOnlyList<RetiredKey> retired)
    {
        Generation = generation;
        Shards = shards;
        Backings = backings;
        Units = units;
        Copies = copies;
        Receipts = receipts;
        Retired = retired;
        Bases = new OracleBases(shards.ToDictionary(shard => shard.Id, shard => shard.ClientBase, StringComparer.Ordinal), oracle: null);
        _shards = shards.ToDictionary(shard => shard.Id, StringComparer.Ordinal);
        _backings = backings.ToDictionary(backing => backing.Id, StringComparer.Ordinal);
        _copies = copies.ToDictionary(copy => (copy.Backing, copy.Type, copy.Id));
        _receiptsByDestination = receipts.ToDictionary(receipt => receipt.Destination);
        _retired = retired.ToDictionary(key => key.Key);
    }

    public string Generation { get; }

    public IReadOnlyList<FixtureShard> Shards { get; }

    public IReadOnlyList<PhysicalBacking> Backings { get; }

    /// <summary>Gets each placement unit's current owner shard id.</summary>
    public IReadOnlyDictionary<string, string> Units { get; }

    public IReadOnlyList<PhysicalCopy> Copies { get; }

    public IReadOnlyList<CopyReceipt> Receipts { get; }

    public IReadOnlyList<RetiredKey> Retired { get; }

    /// <summary>Gets every shard's client base, published or not, keyed by shard id, as <see cref="SeedResolver"/> takes them.</summary>
    public OracleBases Bases { get; }

    public FixtureShard Shard(string id) => _shards[id];

    public PhysicalBacking Backing(string id) => _backings[id];

    /// <summary>The backing a request to the shard's base reaches: serving when published, staged when a candidate; never a retained one.</summary>
    public PhysicalBacking Addressed(FixtureShard shard) =>
        Backings.Single(backing => backing.ShardId == shard.Id && backing.Role == (shard.Published ? BackingRole.Serving : BackingRole.Staged));

    public ResourceKey KeyOf(CopyLocator locator) => new(_backings[locator.Backing].ShardId, locator.Type, locator.Id);

    public ResourceKey KeyOf(PhysicalCopy copy) => KeyOf(copy.Locator);

    public PhysicalCopy? CopyAt(string backing, string type, string id) => _copies.GetValueOrDefault((backing, type, id));

    public PhysicalCopy? CopyAt(CopyLocator locator) =>
        CopyAt(locator.Backing, locator.Type, locator.Id) is { } copy && copy.VersionId == locator.VersionId ? copy : null;

    /// <summary>Whether the row is the one authoritative selection for its key: its unit owner's serving backing, at a key not retired.</summary>
    public bool IsLive(PhysicalCopy copy)
    {
        PhysicalBacking backing = _backings[copy.Backing];
        return backing.Role == BackingRole.Serving && Units[copy.Unit] == backing.ShardId && !_retired.ContainsKey(KeyOf(copy));
    }

    public IEnumerable<PhysicalCopy> Live => Copies.Where(IsLive);

    public PhysicalCopy? LiveAt(ResourceKey key) =>
        _shards.TryGetValue(key.Shard, out FixtureShard? shard) && shard.Published
        && CopyAt(Addressed(shard).Id, key.Type, key.Id) is { } copy && IsLive(copy) ? copy : null;

    public RetiredKey? Retirement(ResourceKey key) => _retired.GetValueOrDefault(key);

    /// <summary>The receipt proving where this exact row (backing and version) was copied from, or null when none does.</summary>
    public CopyReceipt? ReceiptFor(PhysicalCopy copy) => _receiptsByDestination.GetValueOrDefault(copy.Locator);

    /// <summary>
    /// The public key a canonical fullUrl names: the shard with the longest base the url starts with, then exactly
    /// <c>Type/id</c>. Null when no base matches or the rest is not two non-empty segments.
    /// </summary>
    public ResourceKey? Resolve(string canonicalUrl)
    {
        FixtureShard? shard = Shards
            .Where(candidate => canonicalUrl.StartsWith(candidate.ClientBase, StringComparison.Ordinal))
            .MaxBy(candidate => candidate.ClientBase.Length);
        return shard is not null
            && canonicalUrl[shard.ClientBase.Length..].Split('/') is [{ Length: > 0 } type, { Length: > 0 } id]
            && id.IndexOfAny(['?', '#']) < 0
            ? new ResourceKey(shard.Id, type, id)
            : null;
    }

    /// <summary>The row's body as its backing stores it: the seed with each placeholder subject at that owner's public base.</summary>
    public JsonObject Stored(PhysicalCopy copy)
    {
        var body = (JsonObject)copy.Seed.Body.DeepClone();
        if (copy.Seed.Subject is { } reference)
        {
            foreach ((string owner, string placeholder) in OracleSeedGrammar.Placeholders)
            {
                if (reference.StartsWith(placeholder, StringComparison.Ordinal) && _shards.TryGetValue(owner, out FixtureShard? shard))
                {
                    body["subject"]!["reference"] = shard.ClientBase + reference[placeholder.Length..];
                }
            }
        }

        return body;
    }

    public string Marker(PhysicalCopy copy) => ResourceMarker.Of(Stored(copy));

    /// <summary>The live projection as committed seed rows per owning shard, for <see cref="SeedResolver"/>.</summary>
    public OracleSeedSet AuthoritativeSeeds() =>
        OracleSeedSet.FromJson(Live
            .GroupBy(copy => _backings[copy.Backing].ShardId, StringComparer.Ordinal)
            .ToDictionary(
                owner => owner.Key,
                owner => (IReadOnlyList<string>)[new JsonArray([.. owner.Select(copy => copy.Seed.Body.DeepClone())]).ToJsonString()],
                StringComparer.Ordinal));
}

/// <summary>
/// The synthetic content marker of a stored or served body: Patient family and given names, Observation codes and the
/// literal subject. Equal markers do not make two rows one identity; unequal markers prove two rows are not copies.
/// </summary>
internal static class ResourceMarker
{
    /// <exception cref="ArgumentException">The body is neither a Patient nor an Observation.</exception>
    public static string Of(JsonObject body) => Text(body["resourceType"]) switch
    {
        "Patient" => "Patient " + string.Join(
            ";",
            (body["name"] as JsonArray ?? []).OfType<JsonObject>().Select(name => Text(name["family"]) + "," + string.Join(",", Strings(name["given"])))),
        "Observation" => "Observation " + string.Join(
            ",",
            (body["code"]?["coding"] as JsonArray ?? []).OfType<JsonObject>().Select(coding => Text(coding["code"])))
            + " -> " + Text(body["subject"]?["reference"]),
        _ => throw new ArgumentException("Only Patient and Observation bodies carry a marker.", nameof(body)),
    };

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static IEnumerable<string> Strings(JsonNode? node) =>
        (node as JsonArray ?? []).Select(Text).OfType<string>();
}
