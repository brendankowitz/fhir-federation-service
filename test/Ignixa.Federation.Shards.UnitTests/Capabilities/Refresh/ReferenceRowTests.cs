using System.Text;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// Which inventoried Patients a forward-chain name search must leave out: only those clearly unrelated to the name, since
/// engines match names more broadly than can be predicted.
/// </summary>
public sealed class ReferenceRowTests
{
    [Theory]
    [InlineData("""[{"family":"Birch","given":["Cy"]}]""", "Orchid", true)]
    [InlineData("""[]""", "Orchid", false)]
    [InlineData("""[{"family":"123"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch","given":["\u0301"]}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch"}]""", "\u0301", false)]
    [InlineData("""[{"family":"\u0301"}]""", "\u0301", false)]
    [InlineData("""[{"family":"\uD801\uDC28\uD801\uDC29","given":["\uD801\uDC28"]}]""", "\uD801\uDC00\uD801\uDC01", false)]
    [InlineData("""[{"family":"\uD801\uDC28\uD801\uDC29"}]""", "Orchid", true)]
    [InlineData("""[{"family":"\uFB01eld"}]""", "Field", false)]
    [InlineData("""[{"family":"Birch\u2122Orchid"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Orchid"}]""", "Birch\u2122Orchid", false)]
    [InlineData("""[{"family":"Cedar"}]""", "Birch\u2122Orchid", true)]
    [InlineData("""[{"family":"Birch\u2460Orchid"}]""", "Orchid", false)]
    [InlineData("""[{"family":"\u2122"}]""", "Orchid", false)]
    [InlineData("""[{"family":"STRASSE"}]""", "Straße", false)]
    [InlineData("""[{"family":"Straße"}]""", "STRASSE", false)]
    [InlineData("""[{"family":"Straße"}]""", "STRAS", false)]
    [InlineData("""[{"family":"Birch"}]""", "Straße", false)]
    [InlineData("""[{"family":"Birch"}]""", "Strasse", true)]
    [InlineData("""[{"family":"\u1FB3x"}]""", "\u0391\u0399X", false)]
    [InlineData("""[{"family":"Orc","given":["Cy"]}]""", "Orchid", false)]
    [InlineData("""[{"family":"Orchidaceae"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch","given":["Or"]}]""", "Orchid", false)]
    [InlineData("""[{"family":"orchid"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch","text":"Jane Orchid Birch"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch","prefix":["Orch"]}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch","suffix":["ORCHIDII"]}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch"},{"family":"Orchid"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch","given":["Van"]}]""", "Van Orchid", false)]
    [InlineData("""[{"family":"Orchidee"}]""", "Van Orchid", false)]
    [InlineData("""[{"family":"Birch","given":["Cy"]}]""", "Van Orchid", true)]
    [InlineData("""[{"family":"Smith"}]""", "Smith,Jr", false)]
    [InlineData("""[{"family":"Jones","given":["Jr"]}]""", "Smith,Jr", false)]
    public void ClearlyUnrelatedTo_ExcludesOnlyRowsSharingNoPrefixEitherWay(string names, string probe, bool unrelated) =>
        Names(names).ClearlyUnrelatedTo(probe, collation: true).ShouldBe(unrelated);

    /// <summary>
    /// Equivalences only the runtime's Unicode collation and normalization data know, kana types and accents; skipped on a
    /// runtime without them (invariant globalization), where the fallback below applies instead.
    /// </summary>
    [Theory]
    [InlineData("""[{"family":"\u30A2"}]""", "\u3042")]
    [InlineData("""[{"family":"\u3042"}]""", "\u30A2")]
    [InlineData("""[{"family":"\u00D6rchid"}]""", "Orchid")]
    public void WithTheCultureCollation_KanaTypesAndAccentsAreRelated(string names, string probe)
    {
        Assert.SkipUnless(ReferenceRow.CollationAvailable, "This runtime has no culture collation (invariant globalization).");
        Names(names).ClearlyUnrelatedTo(probe, collation: true).ShouldBeFalse();
    }

    /// <summary>
    /// Without the culture collation (invariant globalization), equivalences such as kana types cannot be ruled out, so any
    /// name or name part holding a non-ASCII character discriminates nothing: only ASCII names serve as controls.
    /// </summary>
    [Theory]
    [InlineData("""[{"family":"Birch","given":["Cy"]}]""", "Orchid", true)]
    [InlineData("""[{"family":"Birch","given":["Cy"]}]""", "Van Orchid", true)]
    [InlineData("""[{"family":"Orc"}]""", "Orchid", false)]
    [InlineData("""[{"family":"\u30A2"}]""", "\u3042", false)]
    [InlineData("""[{"family":"\u3042"}]""", "\u30A2", false)]
    [InlineData("""[{"family":"\u30A2"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch"}]""", "\u00D6rchid", false)]
    [InlineData("""[{"family":"Jos\u00E9"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch","given":["Zo\u00EB"]}]""", "Orchid", false)]
    [InlineData("""[{"family":"\uFF22irch"}]""", "Orchid", false)]
    [InlineData("""[{"family":"\uD801\uDC28\uD801\uDC29"}]""", "Orchid", false)]
    public void WithoutTheCultureCollation_OnlyAsciiNamesAreControls(string names, string probe, bool unrelated) =>
        Names(names).ClearlyUnrelatedTo(probe, collation: false).ShouldBe(unrelated);

    /// <summary>The rule the inventory uses is the one for the collation this runtime has.</summary>
    [Theory]
    [InlineData("""[{"family":"\u30A2"}]""", "\u3042")]
    [InlineData("""[{"family":"Birch"}]""", "Orchid")]
    public void ClearlyUnrelatedTo_UsesThisRuntimesCollation(string names, string probe) =>
        Names(names).ClearlyUnrelatedTo(probe).ShouldBe(Names(names).ClearlyUnrelatedTo(probe, ReferenceRow.CollationAvailable));

    /// <summary>
    /// A corpus of name pairs holding compatibility characters (™, ①, ligatures, full-width letters), combining marks, an
    /// expanding fold and a supplementary-plane case pair, each read both ways round.
    /// </summary>
    public static TheoryData<string, string> NamePairs => new()
    {
        { "Birch\u2122Orchid", "Orchid" },
        { "Birch\u2460Orchid", "Orchid" },
        { "\uFB01eld", "Field" },
        { "\uFF2Frchid", "Orchid" },
        { "Jose\u0301", "Jos\u00E9" },
        { "Zoe\u0308y", "Zoey" },
        { "\u0301", "Orchid" },
        { "Stra\u00DFe", "STRAS" },
        { "\U00010400\U00010401", "\U00010428\U00010429" },
        { "\u2122", "TM" },
        { "Birch", "Orchid" },
        { "Van Orchid", "Orchidee" },
    };

    /// <summary>
    /// Adding a form never turns a related pair unrelated: for every pair of form sets S ⊆ T, related under S implies related
    /// under T, with and without the culture collation, in both argument orders. So every form the classifier reads can only
    /// take a candidate out of the controls.
    /// </summary>
    [Theory]
    [MemberData(nameof(NamePairs))]
    public void Relatedness_IsMonotoneInTheForms(string a, string b)
    {
        IReadOnlyList<ReferenceRow.NameForm> all = ReferenceRow.Forms;
        all.Count.ShouldBe(6);
        for (int s = 0; s < 1 << all.Count; s++)
        {
            for (int t = s; t < 1 << all.Count; t = (t + 1) | s)
            {
                ReferenceRow.NameForm[] smaller = Subset(all, s);
                ReferenceRow.NameForm[] larger = Subset(all, t);
                foreach (bool collation in (bool[])[true, false])
                {
                    foreach ((string name, string part) in new[] { (a, b), (b, a) })
                    {
                        if (ReferenceRow.Related(name, part, smaller, collation))
                        {
                            ReferenceRow.Related(name, part, larger, collation).ShouldBeTrue(
                                $"{name} and {part} are related under forms {s} but not under {t} (collation {collation}).");
                        }
                    }
                }
            }
        }
    }

    /// <summary>Under all forms together, the pair the decomposition joins is related, whichever side is probed.</summary>
    [Theory]
    [InlineData("Birch\u2122Orchid", "Orchid")]
    [InlineData("Orchid", "Birch\u2122Orchid")]
    [InlineData("Birch\u2460Orchid", "Orchid")]
    public void CompatibilityCharactersBetweenWords_LeaveEachWordAToken(string name, string part) =>
        ReferenceRow.Related(name, part, ReferenceRow.Forms, collation: false).ShouldBeTrue();

    /// <summary>Every name string the rule reads is decoded as the row arrives; one that cannot be breaks the contract.</summary>
    [Theory]
    [InlineData("""{"text":"\uD800"}""")]
    [InlineData("""{"family":"Ok","prefix":["\uD800"]}""")]
    [InlineData("""{"family":"Ok","suffix":["\uD800"]}""")]
    public void AnUndecodableNameString_IsAContractFailure(string name) =>
        Should.Throw<ShardFailureException>(() => Patient($$"""{"resourceType":"Patient","id":"p","name":[{{name}}]}"""));

    private static ReferenceRow.NameForm[] Subset(IReadOnlyList<ReferenceRow.NameForm> forms, int mask) =>
        [.. forms.Where((_, i) => (mask & (1 << i)) != 0)];

    private static ReferenceRow Names(string names) => Patient($$"""{"resourceType":"Patient","id":"p","name":{{names}}}""");

    private static ReferenceRow Patient(string json) =>
        ReferenceRow.Read(new ShardEntry(new ResourceKey(ShardId.Parse("east"), ResourceType.Parse("Patient"), ResourceId.Parse("p")), "1", null, Encoding.UTF8.GetBytes(json)));
}
