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
    /// <summary>
    /// The longest probe name or name part, in UTF-16 units of the value as stored, that can discriminate; checked before any
    /// reading, so a longer one costs nothing. Every token of every reading is held to it too, since a compatibility
    /// decomposition can lengthen a value. Clinical registries' name fields are far shorter; a longer one merely is no control.
    /// </summary>
    internal const int MaxNameLength = 128;

    /// <summary>
    /// The most tokens one reading of a value can give (the whole value and up to 11 words) and still discriminate: a name part
    /// rarely holds more than a few words, and a formatted text a handful.
    /// </summary>
    internal const int MaxTokensPerReading = 12;

    /// <summary>The most name parts (family, given, prefix, suffix and text, across every name) a control can have.</summary>
    internal const int MaxNameParts = 16;

    /// <summary>
    /// The most token pairs one <see cref="Related"/> call compares; past it the pair is related without comparing any. Within
    /// the ceilings above it is a backstop: the work for one Patient is at most <see cref="MaxNameParts"/> such calls.
    /// </summary>
    internal const int MaxComparisons = 1024;

    private const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;

    public string Id => Entry.Key.Id.Value;

    /// <summary>Gets every <c>code.coding[*].code</c> the resource stores, in order; empty for a Patient.</summary>
    public IReadOnlyList<string> Codes { get; init; } = [];

    /// <summary>Gets whether the stored <c>code</c> deviates from a CodeableConcept of codings with string codes.</summary>
    public bool CodesIrregular { get; init; }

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

            // Every coding and name string is decoded: a row holding one that cannot be decoded is not a row the gateway could
            // serve, wherever it sits.
            (string[] codes, bool irregular) = CodesOf(root);
            (string Part, bool Family)[] names = [.. NamesOf(root)];
            return new ReferenceRow(
                entry, subject, malformed, names.FirstOrDefault(name => name.Family).Part is { Length: > 0 } family ? family : null, [.. names.Select(name => name.Part)])
            {
                Codes = codes,
                CodesIrregular = irregular,
            };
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

    // Every code.coding[*].code string, decoded (an undecodable one throws InvalidOperationException), and whether the code
    // element deviates from that shape anywhere: not an object, a coding list that is not an array, a coding that is not an
    // object, or a code that is not a string. A token search's answer for such a row cannot be predicted.
    private static (string[] Codes, bool Irregular) CodesOf(JsonElement root)
    {
        if (!root.TryGetProperty("code", out JsonElement element))
        {
            return ([], false);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return ([], true);
        }

        if (!element.TryGetProperty("coding", out JsonElement items))
        {
            return ([], false);
        }

        if (items.ValueKind != JsonValueKind.Array)
        {
            return ([], true);
        }

        var codes = new List<string>();
        bool irregular = false;
        foreach (JsonElement item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                irregular = true;
            }
            else if (item.TryGetProperty("code", out JsonElement value))
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    codes.Add(value.GetString()!);
                }
                else
                {
                    irregular = true;
                }
            }
        }

        return ([.. codes], irregular);
    }

    /// <summary>
    /// Whether a search for <paramref name="name"/> must leave this Patient out under any string matching an engine plausibly
    /// applies, so the probe treats returning it as a failure. The row is clearly unrelated only when the name and every one of
    /// its name parts (every family, given, prefix, suffix and text) can discriminate, and no token of the name is related to
    /// any token of any part under any of <see cref="Forms"/>: neither is an ordinal prefix of the other, nor one under the
    /// invariant culture's comparison ignoring case, non-spacing marks, width and kana type.
    /// </summary>
    /// <remarks>
    /// Deliberately conservative and monotone toward "related": engines match names more broadly than can be predicted
    /// (accents, case, words, compatibility characters), so every plausible way to read a name is a form, the tokens of all
    /// of them are pooled, and one related pair of tokens rules the row out. A wrong "related" only narrows the controls, which
    /// can keep the Patient view; a wrong "unrelated" would turn a correct answer cold. A side discriminates nothing when some
    /// form gives it no token holding a letter (a lone combining mark, ™ read raw), when it holds a scalar whose full case
    /// folding expands (ß to ss, which simple case mapping misses and the culture comparison does not prefix-match), or, when
    /// the runtime lacks collation and normalization support (<see cref="CollationAvailable"/>), when it holds any non-ASCII
    /// scalar, since equivalences only that support knows, such as kana types or accents, cannot then be ruled out. A row
    /// without names is never a control. The work is bounded before it starts: a value past <see cref="MaxNameLength"/> or a
    /// reading past <see cref="MaxTokensPerReading"/> discriminates nothing, and a row with more than <see cref="MaxNameParts"/>
    /// name parts is no control.
    /// </remarks>
    public bool ClearlyUnrelatedTo(string name) => ClearlyUnrelatedTo(name, CollationAvailable);

    /// <summary>
    /// Gets whether the runtime's Unicode collation and normalization data are real, probed once by behaviour rather than read
    /// from configuration: the invariant culture equates katakana and hiragana ignoring kana type, ß with SS ignoring case, and
    /// finds a prefix ignoring accents, and compatibility decomposition splits Ö into O and its diaeresis. Under invariant
    /// globalization comparison is ordinal and normalization leaves such text unchanged, so none holds.
    /// </summary>
    internal static bool CollationAvailable { get; } = ProbeCollation();

    /// <summary>
    /// Every way a name is read into tokens: as stored, canonically decomposed and compatibility decomposed, each normalized
    /// before it is split into words and split before each word is normalized. Each form reads the whole value as a token too.
    /// </summary>
    internal static IReadOnlyList<NameForm> Forms { get; } =
    [
        .. new NormalizationForm?[] { null, NormalizationForm.FormD, NormalizationForm.FormKD }
            .SelectMany(normalization => new[] { new NameForm(normalization, SplitFirst: false), new NameForm(normalization, SplitFirst: true) }),
    ];

    /// <summary>The rule of <see cref="ClearlyUnrelatedTo(string)"/> with the culture collation present or absent.</summary>
    internal bool ClearlyUnrelatedTo(string name, bool collation) =>
        NameParts.Count is > 0 and <= MaxNameParts
        && Discriminates(name, collation)
        && NameParts.All(part => Discriminates(part, collation))
        && !NameParts.Any(part => Related(name, part, Forms, collation));

    /// <summary>
    /// Whether some token of <paramref name="name"/> and some token of <paramref name="part"/>, read under any of
    /// <paramref name="forms"/>, are related: either is a prefix of the other, ordinally or, with <paramref name="collation"/>,
    /// under the invariant culture's loosest comparison. A value past <see cref="MaxNameLength"/> is related before any reading,
    /// and a pair whose distinct tokens make more than <see cref="MaxComparisons"/> pairs is related without comparing them.
    /// Monotone in <paramref name="forms"/>: a form only adds tokens, so only more pairs.
    /// </summary>
    internal static bool Related(string name, string part, IEnumerable<NameForm> forms, bool collation)
    {
        if (name.Length > MaxNameLength || part.Length > MaxNameLength)
        {
            return true;
        }

        NameForm[] read = [.. forms];
        string[] searched = [.. read.SelectMany(form => form.Tokens(name)).Distinct(StringComparer.Ordinal)];
        string[] tokens = [.. read.SelectMany(form => form.Tokens(part)).Distinct(StringComparer.Ordinal)];
        return (long)searched.Length * tokens.Length > MaxComparisons
            || tokens.Any(token => searched.Any(other => Prefix(other, token, collation) || Prefix(token, other, collation)));
    }

    // Whether value starts with prefix, ordinally or, when the collation is real, under the invariant culture's loosest comparison.
    private static bool Prefix(string value, string prefix, bool collation) =>
        value.StartsWith(prefix, StringComparison.Ordinal) || (collation && CultureInfo.InvariantCulture.CompareInfo.IsPrefix(value, prefix, Loose));

    // Whether value can tell names apart: it is within the length ceiling as stored, checked first so a longer value is never
    // read; without the collation, it is ASCII; it holds no expanding scalar as stored or decomposed; and every form reads it
    // into at most MaxTokensPerReading tokens, each within the length ceiling, one of them holding a letter.
    private static bool Discriminates(string value, bool collation) =>
        value.Length <= MaxNameLength
        && (collation || Ascii.IsValid(value))
        && !new[] { value, value.Normalize(NormalizationForm.FormD), value.Normalize(NormalizationForm.FormKD) }.Any(read => read.EnumerateRunes().Any(Expands))
        && Forms.All(form => form.Tokens(value).Take(MaxTokensPerReading + 1).ToList() is { Count: <= MaxTokensPerReading } tokens
            && tokens.All(token => token.Length <= MaxNameLength)
            && tokens.Any(token => token.EnumerateRunes().Any(Rune.IsLetter)));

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

    /// <summary>One way to read a name into tokens.</summary>
    /// <param name="Normalization">The normalization applied, or <see langword="null"/> to read the value as stored.</param>
    /// <param name="SplitFirst">Whether the value is split into words before each is normalized, rather than after.</param>
    internal readonly record struct NameForm(NormalizationForm? Normalization, bool SplitFirst)
    {
        /// <summary>
        /// The value whole and each of its words (runs of letters, digits and marks), normalized in this form's order, then
        /// folded by Unicode scalar: every combining mark dropped, each scalar lower- then upper-cased invariantly. Never empty.
        /// </summary>
        public IEnumerable<string> Tokens(string value)
        {
            IEnumerable<string> pieces = SplitFirst
                ? Pieces(value).Select(Normalized)
                : Pieces(Normalized(value));
            return pieces.Select(Fold).Where(token => token.Length > 0);
        }

        private string Normalized(string value) => Normalization is { } form ? value.Normalize(form) : value;

        // The value whole, then each run of letters, digits and marks.
        private static IEnumerable<string> Pieces(string value)
        {
            yield return value;
            var run = new StringBuilder();
            foreach (Rune rune in value.EnumerateRunes())
            {
                if (Rune.IsLetterOrDigit(rune) || IsMark(rune))
                {
                    run.Append(rune);
                }
                else if (run.Length > 0)
                {
                    yield return run.ToString();
                    run.Clear();
                }
            }

            if (run.Length > 0)
            {
                yield return run.ToString();
            }
        }

        private static string Fold(string value)
        {
            var folded = new StringBuilder(value.Length);
            foreach (Rune rune in value.EnumerateRunes().Where(rune => !IsMark(rune)))
            {
                folded.Append(Rune.ToUpperInvariant(Rune.ToLowerInvariant(rune)));
            }

            return folded.ToString();
        }

        private static bool IsMark(Rune rune) =>
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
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
