using System.Collections.Frozen;
using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Oracle;

namespace Ignixa.Federation.Tests.Placement.Fixtures;

/// <summary>A shard's public identity: what a client sees, never which physical server answers.</summary>
/// <param name="ClientBase">The registered base in <see cref="OracleUrl"/> canonical form, tenant path included, ending with one '/'.</param>
/// <param name="Published">Whether the shard is public membership; an unpublished candidate only reserves its alias and base.</param>
internal sealed record FixtureShard(string Id, string Alias, string ClientBase, bool Published);

internal enum BackingRole
{
    /// <summary>The one backing a published shard's base reaches.</summary>
    Serving,

    /// <summary>A populated backing of an unpublished candidate, reachable only by a host that wrongly registers it.</summary>
    Staged,
}

/// <summary>One physical server behind a shard. Its native base never appears in a public identity.</summary>
internal sealed record PhysicalBacking(string Id, string ShardId, string NativeBase, BackingRole Role);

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

/// <summary>
/// One stored row: the committed seed row it was written from (placeholder bases kept), its version and instant. The
/// seed is held as JSON text, so neither the body it was built from nor one read back from it can change the row.
/// </summary>
internal sealed record PhysicalCopy(string Backing, SeedResource Seed, string VersionId, DateTimeOffset LastUpdated)
{
    private readonly (string Owner, string Type, string Id, string Body) _seed = Freeze(Seed);

    /// <summary>Gets a fresh copy of the seed row; changing it changes nothing stored.</summary>
    public SeedResource Seed
    {
        get => new(_seed.Owner, _seed.Type, _seed.Id, (JsonObject)JsonNode.Parse(_seed.Body)!);
        init => _seed = Freeze(value);
    }

    public string Type => _seed.Type;

    public string Id => _seed.Id;

    public CopyLocator Locator => new(Backing, Type, Id, VersionId);

    private static (string Owner, string Type, string Id, string Body) Freeze(SeedResource seed) =>
        (seed.Owner, seed.Type, seed.Id, seed.Body.ToJsonString());
}

/// <summary>
/// Explicit proof that <paramref name="Destination"/> was copied, at that version, from <paramref name="Source"/>.
/// Nothing else maps a copy to its source: equal ids, versions or instants prove nothing.
/// </summary>
internal sealed record CopyReceipt(CopyLocator Destination, CopyLocator Source);

/// <summary>
/// A declared authoritative selection: the public key a correct answer serves, and the exact version it serves. Declared
/// apart from the physical rows so that a row lost from every backing is a broken fixture, not a smaller expectation.
/// </summary>
internal sealed record LiveRow(ResourceKey Key, string VersionId)
{
    public override string ToString() => $"{Key}@{VersionId}";
}

/// <summary>
/// One fixed placement a case is judged against, for its whole walk: shards, the backing each publishes, every physical
/// row, the declared live rows and the copy receipts that explain the other rows. Expected answers are computed only over
/// the declared live rows (<see cref="IsLive"/>); every other row is a staged copy on a shard outside public membership.
/// </summary>
internal sealed class PlacementSnapshot
{
    private readonly Dictionary<string, FixtureShard> _shards;
    private readonly Dictionary<string, PhysicalBacking> _backings;
    private readonly Dictionary<(string Backing, string Type, string Id), PhysicalCopy> _copies;
    private readonly Dictionary<CopyLocator, CopyReceipt> _receiptsByDestination;
    private readonly Dictionary<ResourceKey, PhysicalCopy> _live = [];

    /// <exception cref="ArgumentException">
    /// The placement is not one a deployment could be in: shard or backing identities collide, a base is not canonical,
    /// a shard does not publish exactly one backing of its role, a declared live row is not exactly one physical row on
    /// its published shard's serving backing, a serving row is undeclared, a live reference dangles, a receipt names no
    /// stored row or joins rows of different content, or receipts cycle. The message names the broken fact.
    /// </exception>
    public PlacementSnapshot(
        IReadOnlyList<FixtureShard> shards,
        IReadOnlyList<PhysicalBacking> backings,
        IReadOnlyList<PhysicalCopy> copies,
        IReadOnlyList<LiveRow> live,
        IReadOnlyList<CopyReceipt> receipts)
    {
        // The snapshot owns private copies, so a caller that keeps and later changes its collections cannot change a
        // placement that has already been validated. Every element is an immutable record.
        shards = [.. shards];
        backings = [.. backings];
        copies = [.. copies];
        live = [.. live];
        receipts = [.. receipts];

        Unique(shards, shard => shard.Id, id => $"Two shards share id '{id}'.");
        Unique(shards, shard => shard.Alias, alias => $"Two shards share alias '{alias}'.");
        // OracleBases canonicalizes into a mutable dictionary, so the snapshot keeps a frozen copy of its answer instead.
        Bases = new OracleBases(shards.ToDictionary(shard => shard.Id, shard => shard.ClientBase, StringComparer.Ordinal), oracle: null)
            .Shards.ToFrozenDictionary(StringComparer.Ordinal);
        foreach (FixtureShard shard in shards)
        {
            Require(
                Bases[shard.Id] == shard.ClientBase,
                $"Shard '{shard.Id}' client base '{shard.ClientBase}' is not canonical; it would be '{Bases[shard.Id]}'.");
        }

        Unique(shards, shard => shard.ClientBase, clientBase => $"Two shards share client base '{clientBase}'.");
        _shards = shards.ToDictionary(shard => shard.Id, StringComparer.Ordinal);

        Unique(backings, backing => backing.Id, id => $"Two backings share id '{id}'.");
        Unique(backings, backing => backing.NativeBase, nativeBase => $"Two backings share native base '{nativeBase}'.");
        foreach (PhysicalBacking backing in backings)
        {
            Require(_shards.ContainsKey(backing.ShardId), $"Backing '{backing.Id}' belongs to unknown shard '{backing.ShardId}'.");
        }

        foreach (FixtureShard shard in shards)
        {
            int serving = backings.Count(backing => backing.ShardId == shard.Id && backing.Role == BackingRole.Serving);
            int staged = backings.Count(backing => backing.ShardId == shard.Id && backing.Role == BackingRole.Staged);
            Require(
                !shard.Published || serving == 1,
                $"Published shard '{shard.Id}' must have exactly one serving backing; it has {serving}.");
            Require(!shard.Published || staged == 0, $"Published shard '{shard.Id}' must have no staged backing.");
            Require(
                shard.Published || (serving == 0 && staged == 1),
                $"Unpublished shard '{shard.Id}' must have exactly one staged backing and no serving one.");
        }

        _backings = backings.ToDictionary(backing => backing.Id, StringComparer.Ordinal);

        foreach (PhysicalCopy copy in copies)
        {
            Require(_backings.ContainsKey(copy.Backing), $"Copy {copy.Locator} is stored on unknown backing '{copy.Backing}'.");
            Require(copy.Type is "Patient" or "Observation", $"Copy {copy.Locator} is neither a Patient nor an Observation.");
        }

        Unique(copies, copy => $"Backing '{copy.Backing}' holds {copy.Type}/{copy.Id}", row => row + " twice.");
        _copies = copies.ToDictionary(copy => (copy.Backing, copy.Type, copy.Id));

        Unique(receipts, receipt => receipt.Destination.ToString(), destination => $"Copy {destination} is the destination of more than one receipt.");
        _receiptsByDestination = receipts.ToDictionary(receipt => receipt.Destination);

        Shards = shards;
        Backings = backings;
        Copies = copies;
        LiveRows = live;
        Receipts = receipts;

        ValidateReceiptEndpoints();
        ValidatePlacement();
        ValidateLiveEdges();
        ValidateReceipts();
    }

    public IReadOnlyList<FixtureShard> Shards { get; }

    public IReadOnlyList<PhysicalBacking> Backings { get; }

    public IReadOnlyList<PhysicalCopy> Copies { get; }

    /// <summary>Gets the declared authoritative selections, one per live public key.</summary>
    public IReadOnlyList<LiveRow> LiveRows { get; }

    public IReadOnlyList<CopyReceipt> Receipts { get; }

    /// <summary>Gets every shard's client base, published or not, keyed by shard id, as <see cref="SeedResolver"/> takes them. The map is frozen.</summary>
    public IReadOnlyDictionary<string, string> Bases { get; }

    public FixtureShard Shard(string id) => _shards[id];

    public PhysicalBacking Backing(string id) => _backings[id];

    /// <summary>The backing a request to the shard's base reaches: serving when published, staged when a candidate.</summary>
    public PhysicalBacking Addressed(FixtureShard shard) =>
        Backings.Single(backing => backing.ShardId == shard.Id && backing.Role == (shard.Published ? BackingRole.Serving : BackingRole.Staged));

    public ResourceKey KeyOf(CopyLocator locator) => new(_backings[locator.Backing].ShardId, locator.Type, locator.Id);

    public ResourceKey KeyOf(PhysicalCopy copy) => KeyOf(copy.Locator);

    public PhysicalCopy? CopyAt(string backing, string type, string id) => _copies.GetValueOrDefault((backing, type, id));

    public PhysicalCopy? CopyAt(CopyLocator locator) =>
        CopyAt(locator.Backing, locator.Type, locator.Id) is { } copy && copy.VersionId == locator.VersionId ? copy : null;

    /// <summary>Whether the row is the physical row of a declared live selection, which construction keeps one per key on its owner's serving backing.</summary>
    public bool IsLive(PhysicalCopy copy) => _live.GetValueOrDefault(KeyOf(copy)) == copy;

    public IEnumerable<PhysicalCopy> Live => Copies.Where(IsLive);

    public PhysicalCopy? LiveAt(ResourceKey key) => _live.GetValueOrDefault(key);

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

    private static void Require(bool holds, string message)
    {
        if (!holds)
        {
            throw new ArgumentException(message);
        }
    }

    private static void Unique<T>(IEnumerable<T> items, Func<T, string> key, Func<string, string> message)
    {
        if (items.GroupBy(key, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } repeated)
        {
            throw new ArgumentException(message(repeated.Key));
        }
    }

    // Each declared live row is exactly one physical row, at its version, on its published shard's serving backing, and
    // a serving backing holds only declared rows: the declaration and the physical inventory match one for one.
    private void ValidatePlacement()
    {
        Unique(LiveRows, row => row.Key.ToString(), key => $"Key {key} is declared live twice.");
        foreach (LiveRow row in LiveRows)
        {
            Require(
                _shards.TryGetValue(row.Key.Shard, out FixtureShard? shard) && shard.Published,
                $"Declared live row {row} is not on a published shard.");
            PhysicalBacking serving = Addressed(shard!);
            _live[row.Key] = CopyAt(new CopyLocator(serving.Id, row.Key.Type, row.Key.Id, row.VersionId))
                ?? throw new ArgumentException($"Declared live row {row} has no physical row on backing '{serving.Id}'.");
        }

        foreach (PhysicalCopy copy in Copies.Where(copy => _backings[copy.Backing].Role == BackingRole.Serving))
        {
            Require(IsLive(copy), $"Copy {copy.Locator} on serving backing '{copy.Backing}' is unaccounted: no live row is declared for it.");
        }
    }

    // A live subject must name a live Patient: relative to the row's own shard, or a placeholder for its owner's shard.
    private void ValidateLiveEdges()
    {
        foreach (PhysicalCopy copy in Live.Where(copy => copy.Seed.Subject is not null))
        {
            string reference = copy.Seed.Subject!;
            ResourceKey source = KeyOf(copy);
            ResourceKey? target = OracleSeedGrammar.Placeholders
                .Where(placeholder => reference.StartsWith(placeholder.Value, StringComparison.Ordinal))
                .Select(placeholder => Relative(placeholder.Key, reference[placeholder.Value.Length..]))
                .FirstOrDefault() ?? Relative(source.Shard, reference);
            Require(target is not null, $"{source} has subject '{reference}', which is not Patient/id under a known base.");
            Require(LiveAt(target!) is not null, $"{source} references {target}, which is not live.");
        }

        static ResourceKey? Relative(string shard, string reference) =>
            reference.Split('/') is ["Patient", { Length: > 0 } id] ? new ResourceKey(shard, "Patient", id) : null;
    }

    // A receipt names two distinct rows stored at exactly the stated versions.
    private void ValidateReceiptEndpoints()
    {
        foreach (CopyReceipt receipt in Receipts)
        {
            Require(receipt.Destination != receipt.Source, $"Receipt copies {receipt.Destination} from itself.");
            Require(CopyAt(receipt.Destination) is not null, $"Receipt destination {receipt.Destination} is not a stored row.");
            Require(CopyAt(receipt.Source) is not null, $"Receipt source {receipt.Source} is not a stored row.");
        }
    }

    // A receipt joins rows of one content marker, and following receipts never returns to a row.
    private void ValidateReceipts()
    {
        foreach (CopyReceipt receipt in Receipts)
        {
            Require(
                Marker(CopyAt(receipt.Destination)!) == Marker(CopyAt(receipt.Source)!),
                $"Receipt copies {receipt.Destination} from {receipt.Source} but their markers differ.");
        }

        foreach (CopyReceipt receipt in Receipts)
        {
            var seen = new HashSet<CopyLocator> { receipt.Destination };
            for (CopyLocator at = receipt.Source; _receiptsByDestination.TryGetValue(at, out CopyReceipt? next); at = next.Source)
            {
                Require(seen.Add(at), $"Receipts form a cycle through {at}.");
            }
        }
    }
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
            ((body["code"] as JsonObject)?["coding"] as JsonArray ?? []).OfType<JsonObject>().Select(coding => Text(coding["code"])))
            + " -> " + Text((body["subject"] as JsonObject)?["reference"]),
        _ => throw new ArgumentException("Only Patient and Observation bodies carry a marker.", nameof(body)),
    };

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static IEnumerable<string> Strings(JsonNode? node) =>
        (node as JsonArray ?? []).Select(Text).OfType<string>();
}
