using Ignixa.Federation.Tests.Placement.Fixtures;
using Shouldly;
using static Ignixa.Federation.Tests.Placement.Fixtures.WireBaselines;

namespace Ignixa.Federation.Tests.Placement;

/// <summary>
/// The leak check catches a detail that echoes a served continuation token in any form the detector reads, decoding it
/// as a query value does: <c>+</c> is a space and <c>%2B</c> is a literal plus.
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

    private static IReadOnlyList<ObservedPage> Served(string token) =>
        Walk(OwnerSearch, [EastOwner], []).EditPage(1, bundle => bundle["link"]![1]!["url"] = PlacementFixtures.GatewayRoot + "/Patient?ct=" + token);

    private static Finding Detail(string detail) => new(Surface.Search, FindingReason.InvalidArtifact, 1, null, null, 0, 0, detail);
}
