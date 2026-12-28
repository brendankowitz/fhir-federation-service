using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>
/// The canonical framed identities fed to <see cref="IPlacementKeyProtector"/>. The byte layouts are a persisted
/// contract: every field is a big-endian uint32 byte count followed by the field bytes, in the documented order.
/// </summary>
public sealed class PlacementFrameTests
{
    private const string KeyId = "federation-identity.1";

    // Known answers, computed independently (Python hmac) over the chain frame below with key bytes 1..32.
    private const string RecordKeyVector = "f0a52171b7e3be8d108d6c90782c470c24e1753edbb8d67df3a99ce828c62c0c";
    private const string EvidenceHeadVector = "cbf83f9ca7b853f0038d08588ded34ba794768369d54bf72c3051d4a0842e205";

    // Hand-derived from the spec: shard alias "a1", resource type "Patient", resource id "abc".
    private const string ExactFrameHex =
        "00000002" + "6131"
        + "00000007" + "50617469656e74"
        + "00000003" + "616263";

    // Hand-derived from the spec: stream "placement", chain kind "identity", then the 24-byte exact frame.
    private const string IdentityChainHex =
        "00000009" + "706c6163656d656e74"
        + "00000008" + "6964656e74697479"
        + "00000018" + ExactFrameHex;

    // Hand-derived from PlacementKey's documented encoding: "IPK1", "partition", scope "east".
    private const string PartitionKeyHex =
        "00000004" + "49504b31"
        + "00000009" + "706172746974696f6e"
        + "00000004" + "65617374";

    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly string Token = new('a', 64);

    // federation "f", stable caller "c", interaction kind "create", idempotency token 64 x 'a'.
    private static readonly string LedgerFrameHex =
        "00000001" + "66"
        + "00000001" + "63"
        + "00000006" + "637265617465"
        + "00000040" + string.Concat(Enumerable.Repeat("61", 64));

    private static readonly PlacementKey PartitionKey = PlacementKey.CreatePartition(PlacementScope.Parse("east"));

    [Fact]
    public void Ledger_FramesFederationCallerInteractionKindAndTokenInThatOrder()
    {
        PlacementFrame frame = PlacementFrame.Ledger("f", "c", "create", Token);

        frame.Kind.ShouldBe(PlacementFrameKind.Ledger);
        Hex(frame).ShouldBe(LedgerFrameHex);
    }

    [Fact]
    public void Exact_FramesShardAliasTypeAndIdInThatOrder()
    {
        PlacementFrame frame = PlacementFrame.Exact(Identity("a1", "Patient", "abc"));

        frame.Kind.ShouldBe(PlacementFrameKind.ExactIdentity);
        frame.Bytes.Length.ShouldBe(24);
        Hex(frame).ShouldBe(ExactFrameHex);
    }

    [Fact]
    public void Placement_WrapsThePlacementKeyCanonicalBytes()
    {
        PlacementFrame frame = PlacementFrame.Placement(PartitionKey);

        frame.Kind.ShouldBe(PlacementFrameKind.PlacementKey);
        Hex(frame).ShouldBe(PartitionKeyHex);
    }

    [Fact]
    public void Chain_FramesStreamChainKindAndSubjectFrameInThatOrder()
    {
        PlacementFrame ledger = PlacementFrame.Chain(EvidenceChainKind.Ledger, PlacementFrame.Ledger("f", "c", "create", Token));
        PlacementFrame assignment = PlacementFrame.Chain(EvidenceChainKind.Assignment, PlacementFrame.Placement(PartitionKey));
        PlacementFrame identity = PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(Identity("a1", "Patient", "abc")));

        new[] { ledger, assignment, identity }.ShouldAllBe(frame => frame.Kind == PlacementFrameKind.Chain);
        Hex(ledger).ShouldBe(
            "00000006" + "6c6564676572" + "00000006" + "6c6564676572" + "00000058" + LedgerFrameHex);
        Hex(assignment).ShouldBe(
            "00000009" + "706c6163656d656e74" + "0000000a" + "61737369676e6d656e74" + "0000001d" + PartitionKeyHex);
        identity.Bytes.Length.ShouldBe(53);
        Hex(identity).ShouldBe(IdentityChainHex);
    }

    [Fact]
    public void Exact_IdsThatDifferOnlyInCase_GiveDifferentFrames()
    {
        PlacementFrame lower = PlacementFrame.Exact(Identity("a1", "Patient", "abc"));
        PlacementFrame upper = PlacementFrame.Exact(Identity("a1", "Patient", "ABC"));

        upper.ShouldNotBe(lower);
        Hex(upper).ShouldNotBe(Hex(lower));
    }

    [Fact]
    public void Exact_MovingACharacterAcrossAFieldBoundary_GivesADifferentFrame()
    {
        // Both identities concatenate to "a1Patientabc"; only the field boundary differs.
        PlacementFrame patient = PlacementFrame.Exact(Identity("a1", "Patient", "abc"));
        PlacementFrame patien = PlacementFrame.Exact(Identity("a1", "Patien", "tabc"));

        patien.ShouldNotBe(patient);
        Hex(patien).ShouldNotBe(Hex(patient));
    }

    [Fact]
    public void Exact_TheSameCanonicalShardAlias_GivesTheSameFrame()
    {
        // ShardAlias accepts one spelling only and never normalizes, so separately parsed instances of it are the only
        // way two aliases can be the same, and every other spelling is refused before it can reach a frame.
        PlacementFrame first = PlacementFrame.Exact(Identity("a1", "Patient", "abc"));
        PlacementFrame second = PlacementFrame.Exact(Identity("a1", "Patient", "abc"));

        second.ShouldBe(first);
        second.GetHashCode().ShouldBe(first.GetHashCode());
        Hex(second).ShouldBe(ExactFrameHex);
        foreach (string spelling in new[] { "A1", " a1", "a1 ", "a\u0131" })
        {
            ShardAlias.TryParse(spelling, out _).ShouldBeFalse();
        }
    }

    [Fact]
    public void Chain_RequiresTheSubjectKindTheChainKindFixes()
    {
        PlacementFrame ledger = PlacementFrame.Ledger("f", "c", "create", Token);
        PlacementFrame placement = PlacementFrame.Placement(PartitionKey);
        PlacementFrame exact = PlacementFrame.Exact(Identity("a1", "Patient", "abc"));
        PlacementFrame chain = PlacementFrame.Chain(EvidenceChainKind.Identity, exact);

        foreach (PlacementFrame wrong in new[] { ledger, exact, chain })
        {
            Should.Throw<ArgumentException>(() => PlacementFrame.Chain(EvidenceChainKind.Assignment, wrong)).ParamName.ShouldBe("subject");
        }

        foreach (PlacementFrame wrong in new[] { ledger, placement, chain })
        {
            Should.Throw<ArgumentException>(() => PlacementFrame.Chain(EvidenceChainKind.Identity, wrong)).ParamName.ShouldBe("subject");
        }

        foreach (PlacementFrame wrong in new[] { placement, exact, chain })
        {
            Should.Throw<ArgumentException>(() => PlacementFrame.Chain(EvidenceChainKind.Ledger, wrong)).ParamName.ShouldBe("subject");
        }
    }

    // The claim-facts chain (#118) is a ledger-stream chain of its own over the same ledger frame: framed as stream
    // "ledger", chain kind "claimFacts", then the ledger frame, so its record key and head lock differ from the ledger
    // chain's for the same L.
    [Fact]
    public void Chain_ClaimFacts_FramesTheLedgerStreamAndItsOwnKindOverTheLedgerFrame()
    {
        PlacementFrame ledger = PlacementFrame.Ledger("f", "c", "update", Token);

        PlacementFrame claimFacts = PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, ledger);

        claimFacts.Kind.ShouldBe(PlacementFrameKind.Chain);
        claimFacts.Bytes.ToArray().ShouldBe(PlacementFraming.Frame("ledger"u8.ToArray(), "claimFacts"u8.ToArray(), ledger.Bytes.ToArray()));
        claimFacts.ShouldNotBe(PlacementFrame.Chain(EvidenceChainKind.Ledger, ledger));
        Should.Throw<ArgumentException>(() => PlacementFrame.Chain(EvidenceChainKind.ClaimFacts, PlacementFrame.Exact(Identity("a1", "Patient", "abc"))))
            .ParamName.ShouldBe("subject");
    }

    [Fact]
    public void Chain_RefusesANullSubjectOrUndefinedKind()
    {
        Should.Throw<ArgumentNullException>(() => PlacementFrame.Chain(EvidenceChainKind.Ledger, null!));
        Should.Throw<ArgumentOutOfRangeException>(
            () => PlacementFrame.Chain((EvidenceChainKind)0, PlacementFrame.Ledger("f", "c", "create", Token)));
    }

    [Fact]
    public void Placement_AndExact_RefuseNull()
    {
        Should.Throw<ArgumentNullException>(() => PlacementFrame.Placement(null!));
        Should.Throw<ArgumentNullException>(() => PlacementFrame.Exact(null!));
    }

    [Fact]
    public void RecordKeyAndEvidenceHeadLock_AreKnownAnswersOverTheSameChainFrame()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        PlacementFrame chain = PlacementFrame.Chain(EvidenceChainKind.Ledger, PlacementFrame.Ledger("f", "c", "create", Token));

        protector.ProtectRecordKey(chain).ShouldBe(RecordKeyVector);
        protector.ProtectLock(PlacementLockClass.EvidenceHead, chain).Keyed.ShouldBe(EvidenceHeadVector);
    }

    [Fact]
    public void LedgerLookupAndLedgerLock_AreRecomputedFromReplayFactsAndConfiguredFederationWithoutTheRawHeader()
    {
        const string configuredFederation = "fed";
        byte[] rawHeader = "order-2026-12-26/patient-42"u8.ToArray();

        // Admission sees the raw header once and writes only the token into the replay facts.
        var admission = new HmacPlacementKeyProtector(Key, KeyId);
        var facts = new LedgerReplayFacts("caller", "create", admission.ProtectIdempotencyKey(rawHeader));
        PlacementFrame admitted = PlacementFrame.Ledger(configuredFederation, facts.StableCaller, facts.InteractionKind, facts.IdempotencyToken);
        string lookup = admission.ProtectLedgerLookup(admitted);
        PlacementLockKey applock = admission.ProtectLock(PlacementLockClass.Ledger, admitted);
        string persisted = JsonSerializer.Serialize(facts);

        // Recovery has the persisted facts and the configured federation identity, never the raw header.
        persisted.ShouldNotContain("order-2026-12-26/patient-42");
        LedgerReplayFacts restored = JsonSerializer.Deserialize<LedgerReplayFacts>(persisted)!;
        var recovery = new HmacPlacementKeyProtector(Key.ToArray(), KeyId);
        PlacementFrame recovered = PlacementFrame.Ledger(configuredFederation, restored.StableCaller, restored.InteractionKind, restored.IdempotencyToken);

        recovered.ShouldBe(admitted);
        recovery.ProtectLedgerLookup(recovered).ShouldBe(lookup);
        recovery.ProtectLock(PlacementLockClass.Ledger, recovered).ShouldBe(applock);
        Hex(recovered).ShouldNotContain(Convert.ToHexStringLower(rawHeader));
    }

    [Fact]
    public void Ledger_RefusesARawHeaderOrEmptyFieldsInPlaceOfTheToken()
    {
        Should.Throw<ArgumentException>(() => PlacementFrame.Ledger("f", "c", "create", "order-2026-12-26/patient-42"));
        Should.Throw<ArgumentException>(() => PlacementFrame.Ledger("f", "c", "create", Token.ToUpperInvariant()));
        Should.Throw<ArgumentNullException>(() => PlacementFrame.Ledger("f", "c", "create", null!));
        Should.Throw<ArgumentException>(() => PlacementFrame.Ledger("", "c", "create", Token));
        Should.Throw<ArgumentException>(() => PlacementFrame.Ledger("f", "", "create", Token));
        Should.Throw<ArgumentException>(() => PlacementFrame.Ledger("f", "c", "", Token));
        Should.Throw<ArgumentException>(() => PlacementFrame.Ledger("f", "\ud800", "create", Token));
    }

    [Fact]
    public void Frame_PublicSurfaceIsTheFourBuildersEqualityAndARedactedToString()
    {
        const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        PlacementFrame frame = PlacementFrame.Exact(Identity("a1", "Patient", "abc"));

        typeof(PlacementFrame).GetProperties(Public).ShouldBeEmpty();
        typeof(PlacementFrame).GetFields(Public).ShouldBeEmpty();
        typeof(PlacementFrame).GetEvents(Public).ShouldBeEmpty();
        typeof(PlacementFrame).GetNestedTypes(Public).ShouldBeEmpty();
        typeof(PlacementFrame).GetMethods(Public).Where(method => method.IsSpecialName).ShouldBeEmpty();
        typeof(PlacementFrame).GetMembers(Public)
            .Select(member => member is MethodInfo method
                ? (method.IsStatic ? "static " : string.Empty) + method.ReturnType.Name + " " + method.Name
                    + "(" + string.Join(",", method.GetParameters().Select(parameter => parameter.ParameterType.Name)) + ")"
                : member.MemberType + " " + member.Name)
            .Order(StringComparer.Ordinal)
            .ShouldBe(
            [
                "Boolean Equals(Object)",
                "Boolean Equals(PlacementFrame)",
                "Int32 GetHashCode()",
                "String ToString()",
                "static PlacementFrame Chain(EvidenceChainKind,PlacementFrame)",
                "static PlacementFrame Exact(QualifiedIdentity)",
                "static PlacementFrame Ledger(String,String,String,String)",
                "static PlacementFrame Placement(PlacementKey)",
            ]);
        frame.ToString().ShouldBe("PlacementFrame { Kind = ExactIdentity }");
        frame.ShouldNotBe(PlacementFrame.Chain(EvidenceChainKind.Identity, frame));
        frame.Equals(null).ShouldBeFalse();
    }

    [Fact]
    public void Frame_NoPublicMemberExposesTheBytesOrTheKind()
    {
        Type[] forbidden =
        [
            typeof(byte[]),
            typeof(ReadOnlySpan<byte>),
            typeof(Span<byte>),
            typeof(ReadOnlyMemory<byte>),
            typeof(Memory<byte>),
            typeof(ImmutableArray<byte>),
            typeof(IEnumerable<byte>),
            typeof(PlacementFrameKind),
        ];

        foreach (MemberInfo member in typeof(PlacementFrame).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
        {
            Type[] exposed = member switch
            {
                PropertyInfo property => [property.PropertyType],
                FieldInfo field => [field.FieldType],
                MethodBase method => [.. method.GetParameters().Select(parameter => parameter.ParameterType), .. method is MethodInfo info ? [info.ReturnType] : Type.EmptyTypes],
                _ => [],
            };

            exposed.Where(forbidden.Contains).ShouldBeEmpty($"{member.MemberType} {member.Name} exposes the frame bytes or kind.");
        }
    }

    [Fact]
    public void Frame_HasNoPublicOrProtectedConstructor_SoOnlyTheBuildersCanMakeOne()
    {
        ConstructorInfo[] constructors = typeof(PlacementFrame)
            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);

        constructors.Where(constructor => constructor.IsPublic || constructor.IsFamily || constructor.IsFamilyOrAssembly || constructor.IsAssembly)
            .ShouldBeEmpty();
        constructors.ShouldAllBe(constructor => constructor.IsPrivate);
        typeof(PlacementFrame).IsSealed.ShouldBeTrue();
    }

    [Fact]
    public void Frame_TheSameBytesUnderDifferentKinds_AreNotEqual()
    {
        // The builders cannot give the same bytes two kinds, so this uses the private constructor to prove that equality
        // compares the kind as well as the bytes.
        byte[] bytes = Convert.FromHexString(ExactFrameHex);
        PlacementFrame ledger = RawPlacementFrame.Create(PlacementFrameKind.Ledger, bytes);
        PlacementFrame chain = RawPlacementFrame.Create(PlacementFrameKind.Chain, bytes.ToArray());

        ledger.Equals(chain).ShouldBeFalse();
        chain.Equals(ledger).ShouldBeFalse();
        ledger.Equals((object)chain).ShouldBeFalse();
        ledger.ShouldBe(RawPlacementFrame.Create(PlacementFrameKind.Ledger, bytes.ToArray()));
    }

    private static QualifiedIdentity Identity(string alias, string type, string id) =>
        new(ShardAlias.Parse(alias), ResourceType.Parse(type), ResourceId.Parse(id));

    private static string Hex(PlacementFrame frame) => Convert.ToHexStringLower(frame.Bytes);

    /// <summary>
    /// The ledger-identity part of the documented replay facts. The encrypted envelope is not defined yet, so this
    /// test-local shape stands in for it; federation is deliberately absent because it comes from configuration.
    /// </summary>
    private sealed record LedgerReplayFacts(string StableCaller, string InteractionKind, string IdempotencyToken);
}
