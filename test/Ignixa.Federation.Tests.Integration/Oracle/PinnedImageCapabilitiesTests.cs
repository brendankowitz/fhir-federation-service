using System.Net;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// Whether the pinned images' include declarations qualify for token certification is decided here, from the committed
/// snapshot of what the real images advertise and the single product switch, never from the gateway.
/// </summary>
public sealed class PinnedImageCapabilitiesTests
{
    public static TheoryData<string[], bool, bool> Declarations => new()
    {
        { ["Observation:subject:Patient"], false, true },
        { ["Observation:subject:Patient"], true, true },
        { ["Observation:subject"], false, false },
        { ["Observation:subject"], true, true },
        { ["Observation:subject", "Observation:subject:Patient"], false, true },
        { ["*"], true, false },
        { ["Observation:*"], true, false },
        { ["Observation:subject:Device"], true, false },
        { ["Observation:patient"], true, false },
        { [], true, false },
    };

    [Fact]
    public void TheSnapshot_DescribesBothPinnedImages()
    {
        PinnedImageCapabilities.Images.Select(i => (i.Owner, i.Profile)).ShouldBe(
            [("east", "Ignixa-image-2f07ac88"), ("west", "MicrosoftFhirServer-image-5.2.84")]);
        PinnedImageCapabilities.Images.Single(i => i.Owner == "east").SoftwareVersion
            .ShouldBe("0.6.104+Branch.main.Sha.2f07ac88d655b3e8e87d41c39f6c2b4039b5a8d7");
        PinnedImageCapabilities.Images.Single(i => i.Owner == "west").SoftwareVersion.ShouldBe("5.2.84");
        PinnedImageCapabilities.Images.ShouldAllBe(i => i.ObservationSearchInclude.Contains("Observation:subject"), "both images declare the untyped include");
    }

    /// <summary>The typed include always qualifies; the untyped one only when the product accepts it; wildcards never.</summary>
    [Theory]
    [MemberData(nameof(Declarations))]
    public void ADeclaration_QualifiesByTheTestSideRule(string[] searchInclude, bool productAcceptsUntyped, bool qualifies) =>
        PinnedImageCapabilities.Qualifies(searchInclude, productAcceptsUntyped).ShouldBe(qualifies);

    [Fact]
    public void OwnersMayMixTheTypedAndUntypedForms_WhenTheProductAcceptsTheUntypedOne()
    {
        string[][] owners = [["Observation:subject:Patient"], ["Observation:subject", "*"]];

        owners.All(owner => PinnedImageCapabilities.Qualifies(owner, productAcceptsUntyped: true)).ShouldBeTrue();
        owners.All(owner => PinnedImageCapabilities.Qualifies(owner, productAcceptsUntyped: false)).ShouldBeFalse();
    }

    /// <summary>
    /// Staleness guard: the switch claims the product accepts the untyped form, so at least one pinned image must then qualify;
    /// with the switch off, the typed-only rule rejects both images, so a run would expect the reference view.
    /// </summary>
    [Fact]
    public void TheSwitch_AgreesWithTheSnapshot()
    {
        bool accepted = PinnedImageCapabilities.ProductAcceptsUntypedIncludeDeclaration;
        PinnedImage[] qualifying = [.. PinnedImageCapabilities.Images.Where(i => PinnedImageCapabilities.Qualifies(i.ObservationSearchInclude, accepted))];

        if (accepted)
        {
            qualifying.ShouldNotBeEmpty("the switch says the product accepts the untyped declaration, yet no pinned image qualifies");
        }
        else
        {
            qualifying.ShouldBeEmpty("neither pinned image declares the typed include");
        }

        PinnedImageCapabilities.DeploymentQualifies().ShouldBe(accepted);
    }

    [Theory]
    [InlineData(503, null, nameof(OracleAdmission.Cold))]
    [InlineData(200, """{"rest": [{"resource": [{"type": "Patient"}]}]}""", nameof(OracleAdmission.PatientOnly))]
    [InlineData(200, """{"rest": [{"resource": [{"type": "Patient", "searchRevInclude": ["Observation:subject"]}, {"type": "Observation"}]}]}""", nameof(OracleAdmission.Reference))]
    [InlineData(200, """{"rest": [{"resource": [{"type": "Patient", "searchRevInclude": ["Observation:subject"]}, {"type": "Observation", "searchInclude": ["Observation:subject:Patient"]}]}]}""", nameof(OracleAdmission.TokenCertified))]
    [InlineData(200, """{"rest": [{"resource": [{"type": "Patient", "searchRevInclude": ["Observation:subject"]}, {"type": "Observation", "searchInclude": ["Observation:subject"]}]}]}""", nameof(OracleAdmission.TokenCertified))]
    public void TheGatewaysMetadata_ShowsWhichViewItAdmitted(int status, string? body, string admitted) =>
        GatewayMetadata.Admission((HttpStatusCode)status, body is null ? null : JsonNode.Parse(body)).ShouldBe(Enum.Parse<OracleAdmission>(admitted));

    /// <summary>
    /// Staleness guard on the container run: with the switch off a run expects the reference view, so a gateway that
    /// certified (its metadata publishing the include) disagrees with that expectation. The switch is on now, so the guard
    /// pins the expectation to the explicit off setting; with it on, the expectation is token certification.
    /// </summary>
    [Fact]
    public void AGatewayThatCertifiesWhileTheSwitchIsOff_DisagreesWithTheExpectedAdmission()
    {
        OracleSeedSet supplemented = ExpectedAdmissionTests.WithSupplement(ExpectedAdmissionTests.TokenSupplement("east"), ExpectedAdmissionTests.TokenSupplement("west"));
        OracleAdmission expected = ExpectedAdmission.ForDeployment(supplemented, PinnedImageCapabilities.DeploymentQualifies(productAcceptsUntyped: false)).State;
        JsonNode certifying = JsonNode.Parse("""{"rest": [{"resource": [{"type": "Patient", "searchRevInclude": ["Observation:subject"]}, {"type": "Observation", "searchInclude": ["Observation:subject:Patient"]}]}]}""")!;

        expected.ShouldBe(OracleAdmission.Reference);
        GatewayMetadata.Admission(HttpStatusCode.OK, certifying).ShouldNotBe(expected);
    }
}
