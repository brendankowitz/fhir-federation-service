using System.Globalization;
using System.Text;
using System.Text.Json;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// One inventoried resource: its entry, which unprojected results must reproduce structurally, and what the reference
/// certification reads from it: the stored subject literal (or that a present one is malformed) and the names.
/// </summary>
/// <param name="Entry">The entry as the inventory read it.</param>
/// <param name="Subject">The stored <c>subject.reference</c> literal, or <see langword="null"/> when absent or malformed.</param>
/// <param name="SubjectMalformed">Whether a present subject or reference is not the expected JSON shape.</param>
/// <param name="Name">The first family name, the value the forward-chain probe searches; <see langword="null"/> when absent or empty.</param>
/// <param name="NameParts">Every string of every name: each family, given, prefix, suffix and text, in order.</param>
internal sealed record ReferenceRow(ShardEntry Entry, string? Subject, bool SubjectMalformed, string? Name, IReadOnlyList<string> NameParts)
{
    private const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;

    public string Id => Entry.Key.Id.Value;

    /// <summary>Reads an inventoried resource; an undecodable body breaks the shard's contract, and its value is never kept.</summary>
    /// <exception cref="ShardFailureException">The body cannot be read.</exception>
    public static ReferenceRow Read(ShardEntry entry) =>
        TryRead(entry) ?? throw new ShardFailureException(entry.Key.Shard, ShardFailureReason.ContractViolation, null);

    // A subject that is absent, or a Reference without a literal, is an absent literal. A subject or reference that is
    // present but not the expected JSON shape is malformed, which no classifier may read as naming nothing.
    public static ReferenceRow? TryRead(ShardEntry entry)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(entry.Resource);
            JsonElement root = document.RootElement;
            string? subject = null;
            bool malformed = false;
            if (root.TryGetProperty("subject", out JsonElement reference))
            {
                if (reference.ValueKind != JsonValueKind.Object)
                {
                    malformed = true;
                }
                else if (reference.TryGetProperty("reference", out JsonElement value))
                {
                    malformed = value.ValueKind != JsonValueKind.String;
                    subject = malformed ? null : value.GetString();
                }
            }

            // Every coding and name string is decoded, though no coding is kept: a row holding one that cannot be decoded is not
            // a row the gateway could serve, wherever it sits.
            DecodeEvery(root, "code", "coding", "code");
            (string Part, bool Family)[] names = [.. NamesOf(root)];
            return new ReferenceRow(
                entry, subject, malformed, names.FirstOrDefault(name => name.Family).Part is { Length: > 0 } family ? family : null, [.. names.Select(name => name.Part)]);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="returned"/> is this row: its key, version and instant, and the entire resource compared
    /// structurally (see <see cref="StructuralJson"/>).
    /// </summary>
    public bool SameAs(ShardEntry returned) =>
        returned.Key == Entry.Key
        && string.Equals(returned.VersionId, Entry.VersionId, StringComparison.Ordinal)
        && returned.LastUpdated == Entry.LastUpdated
        && StructuralJson.Equal(Entry.Resource, returned.Resource);

    // Decodes every string leaf of root.property.array[*].leaf; an undecodable one throws InvalidOperationException.
    private static void DecodeEvery(JsonElement root, string property, string array, string leaf)
    {
        if (!root.TryGetProperty(property, out JsonElement element) || element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(array, out JsonElement items) || items.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(leaf, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            {
                _ = value.GetString();
            }
        }
    }

    /// <summary>
    /// Whether a search for <paramref name="name"/> must leave this Patient out under any string matching an engine plausibly
    /// applies, so the probe treats returning it as a failure. Both sides are folded by Unicode scalar, never by UTF-16 unit:
    /// compatibility decomposition, every combining mark dropped, each scalar lower- then upper-cased invariantly. Each is taken
    /// whole and split into its runs of letters and digits. The row is clearly unrelated only when the name and every one of
    /// its name parts (every family, given, prefix, suffix and text) fold to a form holding a letter and hold no scalar whose
    /// full case folding expands, and no form of the name and no form of any part is a prefix of the other, neither ordinally
    /// nor under the invariant culture's comparison ignoring case, non-spacing marks, width and kana type.
    /// </summary>
    /// <remarks>
    /// Deliberately conservative: engines match names more broadly than can be predicted (accents, case, words within text),
    /// so a row sharing any prefix either way is never counted as one the search must exclude. A wrong "related" only narrows
    /// the controls, which can keep the Patient view; a wrong "unrelated" would turn a correct answer cold. So a side that folds
    /// to no letter at all, such as a lone combining mark, discriminates nothing, and a row without names is never a control.
    /// Each check can only find a pair related. The scalar fold is simple case mapping, so a full fold's expansions (ß to ss,
    /// ﬀ to ff) escape it; the culture comparison equates whole expansions but not a prefix ending inside one (STRAS against
    /// Straße), and under invariant globalization it compares ordinally. So a side holding an expanding scalar discriminates
    /// nothing, whatever the platform's collation; and when the collation is not real (<see cref="CollationAvailable"/>),
    /// equivalences only it knows, such as kana types or accents, cannot be ruled out, so a side holding any non-ASCII scalar
    /// discriminates nothing and only ASCII names serve as controls.
    /// </remarks>
    public bool ClearlyUnrelatedTo(string name) => ClearlyUnrelatedTo(name, CollationAvailable);

    /// <summary>
    /// Gets whether the runtime's Unicode collation and normalization data are real, probed once by behaviour rather than read
    /// from configuration: the invariant culture equates katakana and hiragana ignoring kana type, ß with SS ignoring case, and
    /// finds a prefix ignoring accents, and compatibility decomposition splits Ö into O and its diaeresis. Under invariant
    /// globalization comparison is ordinal and normalization leaves such text unchanged, so none holds.
    /// </summary>
    internal static bool CollationAvailable { get; } = ProbeCollation();

    /// <summary>The rule of <see cref="ClearlyUnrelatedTo(string)"/> with the culture collation present or absent.</summary>
    internal bool ClearlyUnrelatedTo(string name, bool collation)
    {
        if (Forms(name, collation) is not { Count: > 0 } searched || NameParts.Count == 0)
        {
            return false;
        }

        var parts = new List<string>();
        foreach (string part in NameParts)
        {
            if (Forms(part, collation) is not { Count: > 0 } forms)
            {
                return false;
            }

            parts.AddRange(forms);
        }

        return !parts.Any(part => searched.Any(form => Related(form, part, collation) || Related(part, form, collation)));
    }

    // Whether value starts with prefix, ordinally or, when the collation is real, under the invariant culture's loosest comparison.
    private static bool Related(string value, string prefix, bool collation) =>
        value.StartsWith(prefix, StringComparison.Ordinal) || (collation && CultureInfo.InvariantCulture.CompareInfo.IsPrefix(value, prefix, Loose));

    private static bool ProbeCollation()
    {
        try
        {
            CompareInfo invariant = CultureInfo.InvariantCulture.CompareInfo;
            return invariant.Compare("\u30A2", "\u3042", Loose) == 0
                && invariant.Compare("Stra\u00DFe", "STRASSE", Loose) == 0
                && invariant.IsPrefix("\u00D6rchid", "orc", Loose)
                && "\u00D6".Normalize(NormalizationForm.FormKD) == "O\u0308";
        }
        catch (Exception exception) when (exception is PlatformNotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    // Whether rune's full case folding (Unicode 18.0 CaseFolding.txt status F) differs from its simple one by expanding, or it is
    // the combining ypogegrammeni, a mark whose folding is a letter.
    private static bool Expands(Rune rune) => rune.Value switch
    {
        0x00DF or 0x0130 or 0x0149 or 0x01F0 or 0x0345 or 0x0390 or 0x03B0 or 0x0587 or 0x1E9E => true,
        >= 0x1E96 and <= 0x1E9A => true,
        0x1F50 or 0x1F52 or 0x1F54 or 0x1F56 => true,
        >= 0x1F80 and <= 0x1FAF => true,
        >= 0x1FB2 and <= 0x1FB4 or 0x1FB6 or 0x1FB7 or 0x1FBC => true,
        >= 0x1FC2 and <= 0x1FC4 or 0x1FC6 or 0x1FC7 or 0x1FCC => true,
        0x1FD2 or 0x1FD3 or 0x1FD6 or 0x1FD7 => true,
        >= 0x1FE2 and <= 0x1FE4 or 0x1FE6 or 0x1FE7 => true,
        >= 0x1FF2 and <= 0x1FF4 or 0x1FF6 or 0x1FF7 or 0x1FFC => true,
        >= 0xFB00 and <= 0xFB06 => true,
        >= 0xFB13 and <= 0xFB17 => true,
        0x1DF95 => true,
        _ => false,
    };

    // The folded value whole, then each of its runs of letters and digits, every form whole scalars; empty when the value folds
    // to no letter or holds an expanding scalar, before or after decomposition, or, without the collation, any non-ASCII scalar,
    // so it can discriminate nothing.
    private static List<string> Forms(string value, bool collation)
    {
        string decomposed = value.Normalize(NormalizationForm.FormKD);
        if (value.EnumerateRunes().Any(Expands) || decomposed.EnumerateRunes().Any(Expands) || (!collation && !Ascii.IsValid(value)))
        {
            return [];
        }

        var folded = new StringBuilder(value.Length);
        bool letter = false;
        foreach (Rune rune in decomposed.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            Rune upper = Rune.ToUpperInvariant(Rune.ToLowerInvariant(rune));
            letter |= Rune.IsLetter(upper);
            folded.Append(upper);
        }

        if (!letter)
        {
            return [];
        }

        string whole = folded.ToString();
        var forms = new List<string> { whole };
        var run = new StringBuilder();
        foreach (Rune rune in whole.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                run.Append(rune);
            }
            else if (run.Length > 0)
            {
                forms.Add(run.ToString());
                run.Clear();
            }
        }

        if (run.Length > 0)
        {
            forms.Add(run.ToString());
        }

        return forms;
    }

    // Every family, given, prefix, suffix and text, in order, each decoded; an undecodable string throws InvalidOperationException.
    private static IEnumerable<(string Part, bool Family)> NamesOf(JsonElement root)
    {
        if (!root.TryGetProperty("name", out JsonElement names) || names.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement name in names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object))
        {
            if (name.TryGetProperty("family", out JsonElement family) && family.ValueKind == JsonValueKind.String)
            {
                yield return (family.GetString()!, true);
            }

            if (name.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
            {
                yield return (text.GetString()!, false);
            }

            foreach (string array in (string[])["given", "prefix", "suffix"])
            {
                if (name.TryGetProperty(array, out JsonElement parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement part in parts.EnumerateArray().Where(g => g.ValueKind == JsonValueKind.String))
                    {
                        yield return (part.GetString()!, false);
                    }
                }
            }
        }
    }
}
