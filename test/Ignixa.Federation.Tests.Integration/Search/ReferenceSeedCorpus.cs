using System.Text.Json.Nodes;
using Ignixa.Federation.Tests.Integration.Adapters;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>One committed resource at its owner's real base.</summary>
/// <param name="Owner">The owner's real base URL, without a trailing slash.</param>
/// <param name="Type">The resource type.</param>
/// <param name="Id">The resource id.</param>
/// <param name="Codes">Every <c>code.coding[*].code</c>; empty for a Patient.</param>
/// <param name="SubjectUrl">The owner-qualified URL of the Patient the subject names, or <see langword="null"/> without a subject.</param>
/// <param name="Given">The Patient's given names, comma-joined as <see cref="NameWalkthroughWitness.GivenName"/> reads them: the marker
/// that tells one owner's <c>Patient/dup</c> from the other's. <see langword="null"/> for an Observation.</param>
internal sealed record SeededResource(string Owner, string Type, string Id, IReadOnlyList<string> Codes, string? SubjectUrl, string? Given = null)
{
    /// <summary>Gets the resource's URL on its owner.</summary>
    public string FullUrl => $"{Owner}/{Type}/{Id}";
}

/// <summary>
/// The committed native seeds, as <c>deploy/prototype/shards/start.py</c> loads them: per owner, the collision corpus
/// (<c>seeds/collision</c>), then the reference supplement (<c>seeds/reference</c>), Patients first. Every subject reference
/// under a reserved placeholder host (<c>https://fhir-east.example.org/</c>, <c>https://fhir-west.example.org/</c>) is
/// rewritten to that owner's real base, exactly as the launcher rewrites it.
/// </summary>
internal static class ReferenceSeedCorpus
{
    /// <summary>The reserved placeholder base of east's Patients in the committed seeds.</summary>
    public const string EastPlaceholder = "https://fhir-east.example.org/";

    /// <summary>The reserved placeholder base of west's Patients in the committed seeds.</summary>
    public const string WestPlaceholder = "https://fhir-west.example.org/";

    /// <summary>The Patient id both owners hold whose family is Orchid: the reference paths' witness.</summary>
    public const string SharedId = "dup";

    /// <summary>Reads one owner's committed resources, Patients first, with the placeholder bases rewritten.</summary>
    /// <param name="side"><c>east</c> or <c>west</c>.</param>
    /// <param name="eastBase">East's real base URL, without a trailing slash.</param>
    /// <param name="westBase">West's real base URL, without a trailing slash.</param>
    /// <param name="supplement">Whether the reference supplement is loaded after the collision corpus.</param>
    public static IReadOnlyList<JsonObject> Load(string side, string eastBase, string westBase, bool supplement = true)
    {
        string root = LocateSeeds();
        string[] corpora = supplement ? ["collision", "reference"] : ["collision"];
        var resources = new List<JsonObject>();
        foreach (string corpus in corpora)
        {
            foreach (JsonNode? node in JsonNode.Parse(File.ReadAllText(Path.Combine(root, corpus, side + ".json")))!.AsArray())
            {
                JsonObject resource = node!.AsObject();
                if (resource["subject"]?["reference"]?.GetValue<string>() is { } reference)
                {
                    resource["subject"]!["reference"] = Rewrite(reference, eastBase, westBase);
                }

                resources.Add(resource);
            }
        }

        return [.. resources.OrderBy(r => r["resourceType"]!.GetValue<string>() != "Patient")];
    }

    /// <summary>Stores both owners' committed resources in the scripted owners, in load order, at the owners' real bases.</summary>
    public static void Seed(ReferenceWitnessWorld world, bool supplement = true)
    {
        foreach ((string side, WitnessOwner owner) in new[] { ("east", world.East), ("west", world.West) })
        {
            foreach (JsonObject resource in Load(side, world.East.BaseUrl, world.West.BaseUrl, supplement))
            {
                string id = resource["id"]!.GetValue<string>();
                if (resource["resourceType"]!.GetValue<string>() == "Patient")
                {
                    JsonObject name = resource["name"]![0]!.AsObject();
                    owner.AddPatient(id, name["family"]!.GetValue<string>(), name["given"]![0]!.GetValue<string>());
                }
                else
                {
                    string[] codes = [.. resource["code"]!["coding"]!.AsArray().Select(c => c!["code"]!.GetValue<string>())];
                    owner.AddObservation(id, resource["subject"]?["reference"]?.GetValue<string>(), codes);
                }
            }
        }
    }

    /// <summary>
    /// The owner-qualified full URL of every committed Observation, on either owner, whose subject names <c>Patient/dup</c> on
    /// either owner, in any spelling: what <c>_revinclude=Observation:subject</c> includes for both Orchids, and what the
    /// forward chain on <c>name=Orchid</c> matches.
    /// </summary>
    public static IReadOnlyList<string> ObservationsOfTheSharedPatients(string eastBase, string westBase)
    {
        string[] dups = [$"Patient/{SharedId}", $"{eastBase}/Patient/{SharedId}", $"{westBase}/Patient/{SharedId}"];
        return
        [
            .. new[] { ("east", eastBase), ("west", westBase) }.SelectMany(owner => Load(owner.Item1, eastBase, westBase)
                .Where(r => r["resourceType"]!.GetValue<string>() == "Observation"
                    && dups.Contains(r["subject"]?["reference"]?.GetValue<string>(), StringComparer.Ordinal))
                .Select(r => $"{owner.Item2}/Observation/{r["id"]!.GetValue<string>()}")),
        ];
    }

    /// <summary>
    /// Every committed resource on either owner, at its owner's real base: what the token OR, <c>_include</c> and <c>_has</c>
    /// expectations are derived from, so no expected base or entry is written by hand.
    /// </summary>
    public static IReadOnlyList<SeededResource> All(string eastBase, string westBase) =>
    [
        .. new[] { ("east", eastBase), ("west", westBase) }.SelectMany(owner => Load(owner.Item1, eastBase, westBase).Select(r =>
        {
            string type = r["resourceType"]!.GetValue<string>();
            string[] codes = [.. (r["code"]?["coding"]?.AsArray() ?? []).Select(c => c!["code"]!.GetValue<string>())];
            string? subject = r["subject"]?["reference"]?.GetValue<string>();
            string? given = type == "Patient"
                ? string.Join(',', r["name"]!.AsArray().SelectMany(n => n!["given"]?.AsArray() ?? []).Select(g => g!.GetValue<string>()))
                : null;
            return new SeededResource(owner.Item2, type, r["id"]!.GetValue<string>(), codes, subject is null ? null : ResolveOn(owner.Item2, subject), given);
        })),
    ];

    // A relative reference names the Patient on the owner that stores it; an absolute one (placeholders already rewritten) names its own.
    private static string ResolveOn(string owner, string reference) =>
        reference.StartsWith("Patient/", StringComparison.Ordinal) ? $"{owner}/{reference}" : reference;

    // A reference under a reserved placeholder host names that owner's real base; anything else is kept as stored.
    private static string Rewrite(string reference, string eastBase, string westBase) =>
        reference.StartsWith(EastPlaceholder, StringComparison.Ordinal) ? $"{eastBase}/{reference[EastPlaceholder.Length..]}"
        : reference.StartsWith(WestPlaceholder, StringComparison.Ordinal) ? $"{westBase}/{reference[WestPlaceholder.Length..]}"
        : reference;

    private static string LocateSeeds()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "test", "fixtures", "federation-oracle", "seeds");
            if (Directory.Exists(Path.Combine(candidate, "collision")))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException($"test/fixtures/federation-oracle/seeds was not found above {AppContext.BaseDirectory}.");
    }
}
