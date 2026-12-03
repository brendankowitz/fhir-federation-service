using System.Text.Json;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The fixed warning outcomes a searchset page carries when its reverse or forward includes are partial or approximate. The
/// text names no resource type, identifier, query value or backend.
/// </summary>
internal static class IncludeOutcomes
{
    /// <summary>The outcome when the caller may not read some requested include source type (reverse) or target type (forward).</summary>
    public static ReadOnlyMemory<byte> Suppressed { get; } =
        Warning("suppressed", "Some included resources were omitted because the caller may not read their type.");

    /// <summary>
    /// The outcome when a forward include met a versioned reference. It states policy, not a result: historical versions are not
    /// fetched, and a target that is included is its current version. It does not say the target was found.
    /// </summary>
    public static ReadOnlyMemory<byte> VersionedReference { get; } =
        Warning("not-supported", "Historical versions are not fetched. If the target is included, its current version is used.");

    /// <summary>The outcome when more eligible includes exist than one page may carry.</summary>
    public static ReadOnlyMemory<byte> Incomplete { get; } =
        Warning("incomplete", "Included resources were truncated at the configured limit.");

    /// <summary>The outcomes one page reports, at most one of each kind, always in this order whichever stage raised them.</summary>
    public static IReadOnlyList<ReadOnlyMemory<byte>> Of(bool suppressed, bool versioned, bool incomplete)
    {
        List<ReadOnlyMemory<byte>> outcomes = [];
        if (suppressed)
        {
            outcomes.Add(Suppressed);
        }

        if (versioned)
        {
            outcomes.Add(VersionedReference);
        }

        if (incomplete)
        {
            outcomes.Add(Incomplete);
        }

        return outcomes;
    }

    private static byte[] Warning(string code, string diagnostics)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("resourceType", "OperationOutcome");
            writer.WriteStartArray("issue");
            writer.WriteStartObject();
            writer.WriteString("severity", "warning");
            writer.WriteString("code", code);
            writer.WriteString("diagnostics", diagnostics);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }
}
