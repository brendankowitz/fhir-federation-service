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
    [InlineData("""[{"family":"STRASSE"}]""", "Straße", false)]
    [InlineData("""[{"family":"Straße"}]""", "STRASSE", false)]
    [InlineData("""[{"family":"Straße"}]""", "STRAS", false)]
    [InlineData("""[{"family":"Birch"}]""", "Straße", false)]
    [InlineData("""[{"family":"Birch"}]""", "Strasse", true)]
    [InlineData("""[{"family":"\u1FB3x"}]""", "\u0391\u0399X", false)]
    [InlineData("""[{"family":"\u30A2"}]""", "\u3042", false)]
    [InlineData("""[{"family":"Orc","given":["Cy"]}]""", "Orchid", false)]
    [InlineData("""[{"family":"Orchidaceae"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Birch","given":["Or"]}]""", "Orchid", false)]
    [InlineData("""[{"family":"orchid"}]""", "Orchid", false)]
    [InlineData("""[{"family":"Örchid"}]""", "Orchid", false)]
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
        Patient($$"""{"resourceType":"Patient","id":"p","name":{{names}}}""").ClearlyUnrelatedTo(probe).ShouldBe(unrelated);

    /// <summary>Every name string the rule reads is decoded as the row arrives; one that cannot be breaks the contract.</summary>
    [Theory]
    [InlineData("""{"text":"\uD800"}""")]
    [InlineData("""{"family":"Ok","prefix":["\uD800"]}""")]
    [InlineData("""{"family":"Ok","suffix":["\uD800"]}""")]
    public void AnUndecodableNameString_IsAContractFailure(string name) =>
        Should.Throw<ShardFailureException>(() => Patient($$"""{"resourceType":"Patient","id":"p","name":[{{name}}]}"""));

    private static ReferenceRow Patient(string json) =>
        ReferenceRow.Read(new ShardEntry(new ResourceKey(ShardId.Parse("east"), ResourceType.Parse("Patient"), ResourceId.Parse("p")), "1", null, Encoding.UTF8.GetBytes(json)));
}
