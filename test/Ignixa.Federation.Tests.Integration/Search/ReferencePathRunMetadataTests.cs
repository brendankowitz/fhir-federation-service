using System.Text.Json;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The shared reference-path run's <c>/metadata</c> assertion, offline: the host must publish the Observation include as
/// <c>Observation:subject:Patient</c> only (design spec §15, item 4), whichever run, scripted or native, executes it.
/// </summary>
public sealed class ReferencePathRunMetadataTests
{
    [Fact]
    public void TheTypedOnlyView_IsAccepted() =>
        Should.NotThrow(() => ReferencePathRun.ShouldPublishTheTypedOnlyReferenceView(Statement("\"Observation:subject:Patient\"")));

    [Theory]
    [InlineData("\"Observation:subject\"")]
    [InlineData("\"Observation:subject:Patient\", \"Observation:subject\"")]
    [InlineData("\"Observation:subject\", \"Observation:subject:Patient\"")]
    [InlineData("\"*\"")]
    [InlineData("\"Observation:*\"")]
    [InlineData("\"Observation:subject:*\"")]
    [InlineData("\"Observation:subject:Patient\", \"*\"")]
    [InlineData("\"Observation:subject:Patient\", \"Observation:subject:Patient\"")]
    [InlineData("\"observation:subject:patient\"")]
    [InlineData("\"Observation:subject:Group\"")]
    [InlineData("")]
    public void AnythingButTheTypedValueAlone_IsRejected(string searchInclude) =>
        Should.Throw<ShouldAssertException>(() => ReferencePathRun.ShouldPublishTheTypedOnlyReferenceView(Statement(searchInclude)));

    [Fact]
    public void AnObservationWithoutSearchInclude_IsRejected() =>
        Should.Throw<ShouldAssertException>(() => ReferencePathRun.ShouldPublishTheTypedOnlyReferenceView(Statement(searchInclude: null)));

    // A statement carrying the Observation resource with the given searchInclude values (raw JSON array items), or none.
    private static JsonElement Statement(string? searchInclude) =>
        JsonElement.Parse($$"""
            {"rest":[{"resource":[
              {"type":"Observation"{{(searchInclude is null ? "" : $",\"searchInclude\":[{searchInclude}]")}}},
              {"type":"Patient","searchRevInclude":["Observation:subject"]}
            ]}]}
            """);
}
