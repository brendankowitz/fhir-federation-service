using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;
using static Ignixa.Federation.Tests.Placement.Fixtures.WireBaselines;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// The leak check catches a detail that echoes a served continuation token in any form the detector reads, decoding it
/// as a query value does: <c>+</c> is a space and <c>%2B</c> is a literal plus. It catches a served body value both as
/// written and JSON-decoded.
/// </summary>
public sealed class ServedTextTests
{
    [Theory]
    [InlineData("zq7k3+opaque", "zq7k3+opaque")]
    [InlineData("zq7k3+opaque", "zq7k3 opaque")]
    [InlineData("zq7k3%2Bopaque", "zq7k3+opaque")]
    [InlineData("zq7k3%20opaque", "zq7k3 opaque")]
    public void DetailEchoingAToken_IsALeak(string served, string echoed) =>
        Should.Throw<ShouldAssertException>(() => ServedText.ShouldNotBeEchoedBy([Detail($"The page repeats {echoed}.")], Served(served)));

    // The twin: a detail that names structure only passes over the same walk.
    [Theory]
    [InlineData("zq7k3+opaque")]
    [InlineData("zq7k3%2Bopaque")]
    public void DetailNamingNoToken_IsNotALeak(string served) =>
        ServedText.ShouldNotBeEchoedBy([Detail("The page repeats an earlier next link.")], Served(served));

    // A body value the server wrote with JSON escapes is the same served text once read, so its decoded form is a leak.
    [Theory]
    [InlineData("Orch\\u0069d", "Orchid")]
    [InlineData("Orch\\u0069d", "Orch\\u0069d")]
    [InlineData("tok\\/east", "tok/east")]
    public void DetailEchoingAnEscapedBodyValue_IsALeak(string served, string echoed) =>
        Should.Throw<ShouldAssertException>(() => ServedText.ShouldNotBeEchoedBy([Detail($"The page repeats {echoed}.")], WithValue(served)));

    [Fact]
    public void DetailNamingNoEscapedBodyValue_IsNotALeak() =>
        ServedText.ShouldNotBeEchoedBy([Detail("The page repeats an earlier next link.")], WithValue("Orch\\u0069d"));

    // Adds a property whose raw JSON text is exactly <paramref name="escaped"/>, as a server could serve it.
    private static IReadOnlyList<ObservedPage> WithValue(string escaped)
    {
        ObservedPage page = Walk(OwnerSearch, [EastOwner])[0];
        const string Anchor = "\"resourceType\":\"Bundle\"";
        page.Body.ShouldContain(Anchor);
        return [page with { Body = page.Body.Replace(Anchor, Anchor + ",\"note\":\"" + escaped + "\"", StringComparison.Ordinal) }];
    }

    private static IReadOnlyList<ObservedPage> Served(string token) =>
        Walk(OwnerSearch, [EastOwner], []).EditPage(1, bundle => bundle["link"]![1]!["url"] = PlacementFixtures.GatewayRoot + "/Patient?ct=" + token);

    private static Finding Detail(string detail) => new(Surface.Search, FindingReason.InvalidArtifact, 1, null, null, 0, 0, detail);
}
