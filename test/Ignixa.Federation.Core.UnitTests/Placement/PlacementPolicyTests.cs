using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class PlacementPolicyTests
{
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ResourceType Organization = ResourceType.Parse("Organization");
    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly ResourceId Id = ResourceId.Parse("A1");
    private static readonly PlacementKey PatientKey = PlacementKeyTests.Resource("east", "Patient", "A1");
    private static readonly PlacementKey EastPartition = PlacementKey.CreatePartition(PlacementScope.Parse("east"));
    private static readonly PlacementPolicy Screening = new(1, Rules((Patient, PlacementRule.IdHash), (Organization, PlacementRule.Partition)));

    [Fact]
    public void TryGetRule_ReturnsTheAllowlistedRule()
    {
        var policy = new PlacementPolicy(3, Rules((Patient, PlacementRule.IdHash), (Organization, PlacementRule.Partition)));

        policy.Version.ShouldBe(3);
        policy.TryGetRule(Patient, out PlacementRule patient).ShouldBeTrue();
        patient.ShouldBe(PlacementRule.IdHash);
        policy.TryGetRule(Organization, out PlacementRule organization).ShouldBeTrue();
        organization.ShouldBe(PlacementRule.Partition);
    }

    [Fact]
    public void TryGetRule_HasNoDefaultForATypeOutsideTheAllowlist()
    {
        var policy = new PlacementPolicy(1, Rules((Patient, PlacementRule.IdHash)));

        policy.TryGetRule(Organization, out _).ShouldBeFalse();
        policy.TryGetRule(ResourceType.Parse("PATIENT"), out _).ShouldBeFalse();
    }

    [Fact]
    public void Policy_CopiesItsRules()
    {
        var source = new List<KeyValuePair<ResourceType, PlacementRule>> { new(Patient, PlacementRule.IdHash) };
        var policy = new PlacementPolicy(1, source);

        source.Add(new(Organization, PlacementRule.Partition));
        source[0] = new(Patient, PlacementRule.Partition);

        policy.TryGetRule(Organization, out _).ShouldBeFalse();
        policy.TryGetRule(Patient, out PlacementRule rule).ShouldBeTrue();
        rule.ShouldBe(PlacementRule.IdHash);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Policy_RejectsANonPositiveVersion(int version)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PlacementPolicy(version, Rules((Patient, PlacementRule.IdHash))));
    }

    [Fact]
    public void Policy_RejectsADuplicateType()
    {
        Should.Throw<ArgumentException>(() =>
            new PlacementPolicy(1, Rules((Patient, PlacementRule.IdHash), (ResourceType.Parse("Patient"), PlacementRule.Partition))));
    }

    [Fact]
    public void Policy_RejectsAnUndefinedRule()
    {
        Should.Throw<ArgumentException>(() => new PlacementPolicy(1, Rules((Patient, (PlacementRule)7))));
    }

    [Fact]
    public void Policy_RejectsAnEmptyAllowlist()
    {
        Should.Throw<ArgumentException>(() => new PlacementPolicy(1, []));
    }

    [Fact]
    public void Policy_RejectsNullRulesAndNullTypes()
    {
        Should.Throw<ArgumentNullException>(() => new PlacementPolicy(1, null!));
        Should.Throw<ArgumentException>(() => new PlacementPolicy(1, Rules((null!, PlacementRule.IdHash))));
    }

    // ---- Screen: the pre-I/O admission gate ----

    public static TheoryData<PlacementInput> AdmittedInputs => new()
    {
        new CreatePlacement(Patient, Id, PatientKey, RequestedShard: null),
        new CreatePlacement(Organization, Id, EastPartition, East),
        new ReplacePlacement(new QualifiedIdentity(East, Patient, Id), PatientKey),
        new DeletePlacement(new QualifiedIdentity(East, Organization, Id)),
    };

    [Theory]
    [MemberData(nameof(AdmittedInputs))]
    public void Screen_AdmitsAnAllowlistedTypeWithItsRulesKeyKind(PlacementInput input)
    {
        Screening.Screen(input).ShouldBeNull();
    }

    public static TheoryData<PlacementInput> UnsupportedInputs => new()
    {
        new CreatePlacement(ResourceType.Parse("Observation"), Id, EastPartition, RequestedShard: null),
        new ReplacePlacement(new QualifiedIdentity(East, ResourceType.Parse("Observation"), Id), EastPartition),
        new DeletePlacement(new QualifiedIdentity(East, ResourceType.Parse("Observation"), Id)),
    };

    [Theory]
    [MemberData(nameof(UnsupportedInputs))]
    public void Screen_RejectsATypeOutsideTheAllowlist(PlacementInput input)
    {
        Screening.Screen(input).ShouldBe(new Reject(PlacementRejectReason.UnsupportedType));
    }

    public static TheoryData<PlacementInput> MismatchedKindInputs => new()
    {
        new CreatePlacement(Patient, Id, EastPartition, RequestedShard: null),
        new CreatePlacement(Organization, ResourceId.Parse("O1"), PlacementKeyTests.Resource("east", "Organization", "O1"), RequestedShard: null),
        new ReplacePlacement(new QualifiedIdentity(East, Patient, Id), EastPartition),
    };

    [Theory]
    [MemberData(nameof(MismatchedKindInputs))]
    public void Screen_RejectsAKeyWhoseKindIsNotTheTypesRule(PlacementInput input)
    {
        Screening.Screen(input).ShouldBe(new Reject(PlacementRejectReason.KeyKindMismatch));
    }

    [Fact]
    public void Screen_RejectsANullInput()
    {
        Should.Throw<ArgumentNullException>(() => Screening.Screen(null!));
    }

    internal static IEnumerable<KeyValuePair<ResourceType, PlacementRule>> Rules(params (ResourceType Type, PlacementRule Rule)[] rules) =>
        rules.Select(rule => new KeyValuePair<ResourceType, PlacementRule>(rule.Type, rule.Rule)).ToList();
}
