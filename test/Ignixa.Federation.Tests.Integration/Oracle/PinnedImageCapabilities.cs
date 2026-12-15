using System.Net;
using System.Text.Json.Nodes;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>One pinned shard image's advertised facts, from pinned-image-capabilities.json.</summary>
internal sealed record PinnedImage(
    string Owner,
    string Profile,
    string Image,
    string SoftwareName,
    string SoftwareVersion,
    IReadOnlyList<string> ObservationSearchInclude);

/// <summary>
/// Whether the pinned images' include declarations qualify a deployment for token certification, decided from the
/// committed snapshot of what the real images advertise (pinned-image-capabilities.json, beside this file) and one switch.
/// Nothing here reads the gateway or calls product code.
/// </summary>
internal static class PinnedImageCapabilities
{
    public const string TypedInclude = "Observation:subject:Patient";
    public const string UntypedInclude = "Observation:subject";

    /// <summary>
    /// Gets whether the gateway product accepts the untyped <c>Observation:subject</c> include declaration, as well as the
    /// typed <c>Observation:subject:Patient</c>, when it certifies token arity. This switch encodes the gateway product's
    /// declaration rule and nothing else: it says nothing about the images, the seeds or the probes. Today's product
    /// accepts only the typed form, which neither pinned image declares. Linden's product PR
    /// (personal/bkowitz/v1-typed-include-advert), which accepts either form on each owner and never a wildcard, flips it
    /// to <see langword="true"/> in the same change.
    /// </summary>
    public static bool ProductAcceptsUntypedIncludeDeclaration => false;

    /// <summary>Gets the snapshot of the pinned images' advertisements, east then west.</summary>
    public static IReadOnlyList<PinnedImage> Images { get; } = Load();

    /// <summary>
    /// Whether one owner's Observation <c>searchInclude</c> declaration qualifies: the typed include always; the untyped
    /// one when the product accepts it; a wildcard (<c>*</c>, <c>Observation:*</c>) never.
    /// </summary>
    public static bool Qualifies(IReadOnlyList<string> searchInclude, bool productAcceptsUntyped) =>
        searchInclude.Contains(TypedInclude, StringComparer.Ordinal)
        || (productAcceptsUntyped && searchInclude.Contains(UntypedInclude, StringComparer.Ordinal));

    /// <summary>Whether every pinned image's declaration qualifies, under the product switch unless told otherwise.</summary>
    public static bool DeploymentQualifies(bool? productAcceptsUntyped = null) =>
        Images.All(image => Qualifies(image.ObservationSearchInclude, productAcceptsUntyped ?? ProductAcceptsUntypedIncludeDeclaration));

    private static PinnedImage[] Load()
    {
        string path = Path.Combine(Path.GetDirectoryName(OracleFixtures.LocateManifest())!, "..", "..", "Ignixa.Federation.Tests.Integration", "Oracle", "pinned-image-capabilities.json");
        JsonNode snapshot = JsonNode.Parse(File.ReadAllText(path)) ?? throw new InvalidDataException($"{path} is empty.");
        return
        [
            .. snapshot["images"]!.AsArray().Select(image => new PinnedImage(
                image!["owner"]!.GetValue<string>(),
                image["profile"]!.GetValue<string>(),
                image["image"]!.GetValue<string>(),
                image["software"]!["name"]!.GetValue<string>(),
                image["software"]!["version"]!.GetValue<string>(),
                [.. image["observationSearchInclude"]!.AsArray().Select(value => value!.GetValue<string>())])),
        ];
    }
}

/// <summary>Reads which view a gateway admitted from its own <c>/metadata</c>, to compare with the derived expectation.</summary>
internal static class GatewayMetadata
{
    /// <returns>
    /// <see cref="OracleAdmission.Cold"/> for a 503; for a 200, the view its resources publish (the include, typed or
    /// untyped, marks token certification); otherwise null.
    /// </returns>
    public static OracleAdmission? Admission(HttpStatusCode status, JsonNode? capabilities)
    {
        if (status == HttpStatusCode.ServiceUnavailable)
        {
            return OracleAdmission.Cold;
        }

        JsonObject[] resources = [.. (capabilities?["rest"]?[0]?["resource"] as JsonArray ?? []).OfType<JsonObject>()];
        JsonObject? patient = resources.FirstOrDefault(r => (string?)r["type"] == "Patient");
        JsonObject? observation = resources.FirstOrDefault(r => (string?)r["type"] == "Observation");
        return (status, patient, observation) switch
        {
            (not HttpStatusCode.OK, _, _) or (_, null, _) => null,
            (_, _, null) => OracleAdmission.PatientOnly,
            _ when !Strings(patient["searchRevInclude"]).Contains("Observation:subject") => null,
            _ when Strings(observation["searchInclude"]).Any(include => include is PinnedImageCapabilities.TypedInclude or PinnedImageCapabilities.UntypedInclude)
                => OracleAdmission.TokenCertified,
            _ => OracleAdmission.Reference,
        };
    }

    private static string[] Strings(JsonNode? node) => [.. (node as JsonArray ?? []).Select(item => (string?)item).OfType<string>()];
}
