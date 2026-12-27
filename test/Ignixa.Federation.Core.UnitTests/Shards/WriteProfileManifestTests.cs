using System.Reflection;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Shards;

/// <summary>
/// A write profile declares capability status per pinned build. Every public path yields Candidate only, so nothing
/// public can certify a capability.
/// </summary>
public sealed class WriteProfileManifestTests
{
    private static readonly string Evidence = new('e', 64);

    [Fact]
    public void IgnixaPinned_DeclaresOnlyTheIfMatchUpdateCapability_AsACandidate()
    {
        WriteProfileManifest profile = WriteProfileManifest.IgnixaPinned;

        profile.Pin.ShouldBe("ignixa@2f07ac88");
        profile.StatusOf(WriteCapability.MonotonicIfMatchUpdateApplied).ShouldBe(CapabilityStatus.Candidate);
        profile.StatusOf(WriteCapability.Delete).ShouldBeNull();
        profile.StatusOf(WriteCapability.MonotonicSentinelCreateApplied).ShouldBeNull();
        profile.StatusOf(WriteCapability.MonotonicTransactionApplied).ShouldBeNull();
        profile.StatusOf(WriteCapability.BackendNoOpAttribution).ShouldBeNull();
    }

    [Fact]
    public void MsFhir5284_DeclaresNoCapability()
    {
        WriteProfileManifest profile = WriteProfileManifest.MsFhir5284;

        profile.Pin.ShouldBe("msfhir@2a67597a");
        Enum.GetValues<WriteCapability>().ShouldAllBe(capability => profile.StatusOf(capability) == null);
    }

    [Fact]
    public void DeclaredProfiles_CertifyNothing()
    {
        foreach (WriteProfileManifest profile in new[] { WriteProfileManifest.IgnixaPinned, WriteProfileManifest.MsFhir5284 })
        {
            Enum.GetValues<WriteCapability>().ShouldAllBe(capability => !profile.IsCertified(capability));
        }
    }

    [Fact]
    public void Declare_YieldsCandidatesOnly()
    {
        WriteProfileManifest profile = WriteProfileManifest.Declare(
            "custom@1", [WriteCapability.Delete, WriteCapability.MonotonicTransactionApplied]);

        profile.Pin.ShouldBe("custom@1");
        profile.StatusOf(WriteCapability.Delete).ShouldBe(CapabilityStatus.Candidate);
        profile.StatusOf(WriteCapability.MonotonicTransactionApplied).ShouldBe(CapabilityStatus.Candidate);
        profile.StatusOf(WriteCapability.MonotonicIfMatchUpdateApplied).ShouldBeNull();
        Enum.GetValues<WriteCapability>().ShouldAllBe(capability => !profile.IsCertified(capability));
        WriteProfileManifest.Declare("empty@1", []).StatusOf(WriteCapability.Delete).ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Declare_RefusesABlankPin(string pin) =>
        Should.Throw<ArgumentException>(() => WriteProfileManifest.Declare(pin, []));

    [Fact]
    public void Declare_RefusesNullsDuplicatesAndUndefinedCapabilities()
    {
        Should.Throw<ArgumentNullException>(() => WriteProfileManifest.Declare(null!, []));
        Should.Throw<ArgumentNullException>(() => WriteProfileManifest.Declare("p@1", null!));
        Should.Throw<ArgumentException>(
            () => WriteProfileManifest.Declare("p@1", [WriteCapability.Delete, WriteCapability.Delete]));
        Should.Throw<ArgumentOutOfRangeException>(() => WriteProfileManifest.Declare("p@1", [(WriteCapability)0]));
        Should.Throw<ArgumentOutOfRangeException>(() => WriteProfileManifest.Declare("p@1", [(WriteCapability)99]));
    }

    [Fact]
    public void Certify_RaisesOneDeclaredCapability_OnACopy()
    {
        WriteProfileManifest original = WriteProfileManifest.Declare(
            "custom@1", [WriteCapability.Delete, WriteCapability.MonotonicIfMatchUpdateApplied]);

        WriteProfileManifest certified = original.Certify(WriteCapability.Delete, Evidence);

        certified.Pin.ShouldBe(original.Pin);
        certified.StatusOf(WriteCapability.Delete).ShouldBe(CapabilityStatus.Certified);
        certified.IsCertified(WriteCapability.Delete).ShouldBeTrue();
        certified.StatusOf(WriteCapability.MonotonicIfMatchUpdateApplied).ShouldBe(CapabilityStatus.Candidate);
        certified.IsCertified(WriteCapability.MonotonicIfMatchUpdateApplied).ShouldBeFalse();
        original.StatusOf(WriteCapability.Delete).ShouldBe(CapabilityStatus.Candidate);
        WriteProfileManifest.IgnixaPinned.Certify(WriteCapability.MonotonicIfMatchUpdateApplied, Evidence);
        WriteProfileManifest.IgnixaPinned.IsCertified(WriteCapability.MonotonicIfMatchUpdateApplied).ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("nothex")]
    [InlineData("EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE")]
    public void Certify_RefusesEvidenceThatIsNotASha256(string hash) =>
        Should.Throw<ArgumentException>(
            () => WriteProfileManifest.IgnixaPinned.Certify(WriteCapability.MonotonicIfMatchUpdateApplied, hash));

    [Fact]
    public void Certify_RefusesAnUndeclaredCapability()
    {
        Should.Throw<ArgumentException>(() => WriteProfileManifest.IgnixaPinned.Certify(WriteCapability.Delete, Evidence));
        Should.Throw<ArgumentException>(() => WriteProfileManifest.MsFhir5284.Certify(WriteCapability.Delete, Evidence));
    }

    [Fact]
    public void NoPublicPath_ProducesACertifiedStatus()
    {
        Type type = typeof(WriteProfileManifest);

        type.IsSealed.ShouldBeTrue();
        type.GetConstructors().ShouldBeEmpty();
        type.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).ShouldBeNull();
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == type)
            .Select(method => method.Name)
            .ShouldBe(["get_IgnixaPinned", "get_MsFhir5284", "Declare"], ignoreOrder: true);
        type.GetMethod("Certify", BindingFlags.NonPublic | BindingFlags.Instance)!.IsAssembly.ShouldBeTrue();
    }

    [Fact]
    public void Enums_HaveNoZeroValue_AndPinnedMembers()
    {
        Enum.GetValues<CapabilityStatus>().ShouldBe([CapabilityStatus.Candidate, CapabilityStatus.Certified]);
        Enum.GetValues<WriteCapability>().ShouldBe([
            WriteCapability.Delete,
            WriteCapability.MonotonicIfMatchUpdateApplied,
            WriteCapability.MonotonicSentinelCreateApplied,
            WriteCapability.MonotonicTransactionApplied,
            WriteCapability.BackendNoOpAttribution,
        ]);
        Enum.IsDefined((CapabilityStatus)0).ShouldBeFalse();
        Enum.IsDefined((WriteCapability)0).ShouldBeFalse();
    }
}
