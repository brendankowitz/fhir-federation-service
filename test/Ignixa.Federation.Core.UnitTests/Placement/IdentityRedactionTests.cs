using System.Reflection;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>
/// Placement and evidence values can name a patient's resource, so formatting and guard failures must never reveal a
/// raw resource id or reservation owner, including when a value is nested inside a record that is logged.
/// </summary>
public sealed class IdentityRedactionTests
{
    private const string RawId = "raw-id-7f3c";
    private static readonly string RawOwner = "7f3c" + new string('e', 60);

    private static readonly string[] Namespaces = ["Ignixa.Federation.Core.Placement", "Ignixa.Federation.Core.Evidence"];

    // A frame holds an identity's encoded bytes, so it counts as a raw identity even though its field is a byte array.
    private static readonly Type[] RawIdentityRoots = [typeof(ResourceId), typeof(ReservationOwner), typeof(PlacementFrame)];

    private static readonly PlacementScope Scope = PlacementScope.Parse("east");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ResourceId Id = ResourceId.Parse(RawId);
    private static readonly PlacementKey Key = PlacementKey.CreateResource(Scope, Patient, Id);
    private static readonly QualifiedIdentity Identity = new(ShardAlias.Parse("k7q2"), Patient, Id);
    private static readonly ReservationOwner Owner = ReservationOwner.Parse(RawOwner);
    private static readonly IdentityRecord Row = new(Identity, Key, 1, IdentityState.Reserved, Owner);
    private static readonly SentinelId Sentinel = SentinelId.New();
    private static readonly ControlMarkerId Marker = ControlMarkerId.New();
    private static readonly RegisteredMarker Registered = new(
        Marker.For(Identity.ShardAlias, Patient), Sentinel, Guid.NewGuid(), new string('c', 64),
        new BackendLineage(Identity.ShardAlias, Guid.NewGuid(), 1));

    private static readonly IReadOnlyDictionary<Type, object> Samples = new Dictionary<Type, object>
    {
        [typeof(QualifiedIdentity)] = Identity,
        [typeof(PlacementKey)] = Key,
        [typeof(ReservationOwner)] = Owner,
        [typeof(SentinelId)] = Sentinel,
        [typeof(ControlMarkerId)] = Marker,
        [typeof(LineageWitness)] = new LineageWitness(
            Marker.For(Identity.ShardAlias, Patient), new BackendLineage(Identity.ShardAlias, Guid.NewGuid(), 1)),
        [typeof(RegisteredMarker)] = Registered,
        [typeof(MarkerRegistration)] = new MarkerRegistration(Identity.ShardAlias, Registered, new RegisterPosition(2, new string('d', 64))),
        [typeof(PlacementFrame)] = PlacementFrame.Exact(Identity),
        [typeof(CreatePlacement)] = new CreatePlacement(Patient, Id, Key, RequestedShard: null),
        [typeof(ReplacePlacement)] = new ReplacePlacement(Identity, Key),
        [typeof(DeletePlacement)] = new DeletePlacement(Identity),
        [typeof(IdentityRecord)] = Row,
        [typeof(ReservedCreate)] = new ReservedCreate(Row, SentinelRow(Owner)),
        [typeof(Assignment)] = new Assignment(Key, Identity.ShardAlias, 1, 1),
        [typeof(RoutingSnapshot)] = new RoutingSnapshot(
            new string('0', 64), 1, 1, new ActivationVersion(Guid.NewGuid(), 0), new DeletePlacement(Identity),
            [new Assignment(Key, Identity.ShardAlias, 1, 1)], [Row]),
        [typeof(AdmissionBinding)] = new AdmissionBinding(
            new string('a', 64), Guid.NewGuid(), new string('b', 64), new Target(Identity.ShardAlias, 1, 1), DispatchInteraction.Create,
            [Identity], new Dictionary<QualifiedIdentity, SentinelId> { [Identity] = Sentinel }),
    };

    public static TheoryData<string> SampleTypes() => [.. Samples.Keys.Select(type => type.FullName!)];

    [Fact]
    public void EveryPlacementAndEvidenceTypeHoldingARawIdentity_IsCovered()
    {
        Type[] holders = [.. typeof(PlacementKey).Assembly.GetTypes()
            .Where(type => Namespaces.Contains(type.Namespace) && !type.IsAbstract && !IsCompilerGenerated(type))
            .Where(type => HoldsRawIdentity(type, []))];

        // Holders without a sample are classes built only from internal proofs; they must keep object's type-name
        // ToString, which cannot reveal a field, directly or nested.
        Samples.Keys.ShouldBeSubsetOf(holders);
        holders.Where(type => !Samples.ContainsKey(type))
            .ShouldAllBe(type => !type.IsValueType && type.GetMethod(nameof(ToString), Type.EmptyTypes)!.DeclaringType == typeof(object));
    }

    [Theory]
    [MemberData(nameof(SampleTypes))]
    public void Formatting_NeverRevealsTheRawIdentity(string typeName)
    {
        object sample = Samples.Single(pair => pair.Key.FullName == typeName).Value;

        ShouldNotReveal(sample.ToString());
        ShouldNotReveal($"{sample}");
        ShouldNotReveal(new Envelope(sample, [sample]).ToString());
    }

    [Fact]
    public void Formatting_KeepsTheNonSensitiveParts()
    {
        Identity.ToString().ShouldBe("QualifiedIdentity { ShardAlias = k7q2, Type = Patient, Id = <redacted> }");
        Samples[typeof(CreatePlacement)].ToString()
            .ShouldBe("CreatePlacement { Type = Patient, Id = <redacted>, Key = PlacementKey { Kind = Resource }, RequestedShard =  }");
        Samples[typeof(PlacementFrame)].ToString().ShouldBe("PlacementFrame { Kind = ExactIdentity }");
    }

    [Fact]
    public void GuardFailures_NeverRevealTheRawIdentity()
    {
        PlacementKey other = PlacementKey.CreateResource(Scope, Patient, ResourceId.Parse("other-7f3c"));
        Exception[] failures =
        [
            Should.Throw<ArgumentException>(() => new CreatePlacement(Patient, Id, other, RequestedShard: null)),
            Should.Throw<ArgumentException>(() => new ReplacePlacement(Identity, other)),
            Should.Throw<ArgumentException>(() => new IdentityRecord(Identity, other, 1, IdentityState.Reserved, Owner)),
            Should.Throw<ArgumentException>(() => ResourceId.Parse(RawId + "/x")),
            Should.Throw<ArgumentException>(() => ReservationOwner.Parse(RawOwner + "0")),
            Should.Throw<ArgumentException>(() => PlacementKey.Parse(Key.Value + "00")),
            Should.Throw<ArgumentException>(() => PlacementKey.Parse(Key.Value[8..])),
            Should.Throw<ArgumentOutOfRangeException>(() => new IdentityRecord(Identity, Key, 0, IdentityState.Reserved, Owner)),
            Should.Throw<ArgumentOutOfRangeException>(() => new IdentityRecord(Identity, Key, 1, (IdentityState)99, Owner)),
            Should.Throw<ArgumentException>(() => new AdmissionBinding(
                new string('a', 64), Guid.NewGuid(), new string('b', 64), new Target(Identity.ShardAlias, 1, 1), DispatchInteraction.Transaction,
                [Identity, Sentinel.For(Identity)])),
            Should.Throw<ArgumentException>(() => new AdmissionBinding(
                new string('a', 64), Guid.NewGuid(), new string('b', 64), new Target(Identity.ShardAlias, 1, 1), DispatchInteraction.Update,
                [Identity], new Dictionary<QualifiedIdentity, SentinelId> { [Identity] = Sentinel })),
            Should.Throw<ArgumentException>(() => new LineageWitness(
                Marker.For(ShardAlias.Parse("other"), Patient), new BackendLineage(Identity.ShardAlias, Guid.NewGuid(), 1))),
            Should.Throw<ArgumentException>(() => new LineageWitness(
                Identity, new BackendLineage(Identity.ShardAlias, Guid.NewGuid(), 1))),
            Should.Throw<ArgumentException>(() => new RegisteredMarker(
                Identity, Sentinel, Guid.NewGuid(), new string('c', 64), new BackendLineage(Identity.ShardAlias, Guid.NewGuid(), 1))),
            Should.Throw<ArgumentException>(() => new RegisteredMarker(
                Marker.For(ShardAlias.Parse("other"), Patient), Sentinel, Guid.NewGuid(), new string('c', 64),
                new BackendLineage(Identity.ShardAlias, Guid.NewGuid(), 1))),
            Should.Throw<ArgumentException>(() => new ReservedCreate(Row, SentinelRow(ReservationOwner.Parse(new string('f', 64))))),
            Should.Throw<ArgumentException>(() => new ReservedCreate(Row, Row)),
            Should.Throw<ArgumentException>(() => new IdentityRecord(
                Sentinel.For(Identity), PlacementKey.CreateResource(Scope, Patient, Sentinel.Value), 1, IdentityState.Reserved, Owner)),
            Should.Throw<ArgumentException>(() => new ReservedCreate(
                Row, new IdentityRecord(Sentinel.For(Identity), PlacementKey.CreatePartition(Scope), 1, IdentityState.Reserved, Owner))),
        ];

        foreach (Exception failure in failures)
        {
            ShouldNotReveal(failure.ToString());
        }
    }

    private static void ShouldNotReveal(string? text)
    {
        text.ShouldNotBeNull();
        text.ShouldNotContain(RawId);
        text.ShouldNotContain(RawOwner);
        text.ShouldNotContain(Key.Value);
        text.ShouldNotContain(Sentinel.Value.Value, Case.Insensitive);
        text.ShouldNotContain(Marker.Value.Value, Case.Insensitive);
    }

    // A value is identity-bearing if a field (including a backing field) holds a raw identity directly, inside a
    // collection or nullable, or through another identity-bearing type; an abstract type is if any variant is.
    private static bool HoldsRawIdentity(Type type, HashSet<Type> visiting)
    {
        if (RawIdentityRoots.Contains(type))
        {
            return true;
        }

        if (type.Assembly != typeof(PlacementKey).Assembly || !visiting.Add(type))
        {
            return type.IsArray && HoldsRawIdentity(type.GetElementType()!, visiting)
                || type.IsGenericType && type.GetGenericArguments().Any(argument => HoldsRawIdentity(argument, visiting));
        }

        bool variant = type.IsAbstract && type.Assembly.GetTypes()
            .Any(candidate => candidate.IsSubclassOf(type) && HoldsRawIdentity(candidate, visiting));
        return variant || FieldsOf(type).Any(field => HoldsRawIdentity(field.FieldType, visiting));
    }

    private static IEnumerable<FieldInfo> FieldsOf(Type type)
    {
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                yield return field;
            }
        }
    }

    private static IdentityRecord SentinelRow(ReservationOwner owner) =>
        new(Sentinel.For(Identity), Key, 1, IdentityState.Reserved, owner);

    private static bool IsCompilerGenerated(Type type) =>
        type.Name.Contains('<', StringComparison.Ordinal) || type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute));

    private sealed record Envelope(object Inner, IReadOnlyList<object> Items);
}
