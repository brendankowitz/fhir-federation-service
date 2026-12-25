using System.Text.Json;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>
/// The canonical framed identities fed to <see cref="IPlacementKeyProtector"/>. The byte layouts are a persisted
/// contract: every field is a big-endian uint32 byte count followed by the field bytes, in the documented order.
/// </summary>
public sealed class PlacementIdentityFramesTests
{
    private const string KeyId = "federation-identity.1";

    // Known answers, computed independently (Python hmac) over the chain frame below with key bytes 1..32.
    private const string RecordKeyVector = "f0a52171b7e3be8d108d6c90782c470c24e1753edbb8d67df3a99ce828c62c0c";
    private const string EvidenceHeadVector = "cbf83f9ca7b853f0038d08588ded34ba794768369d54bf72c3051d4a0842e205";
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly string Token = new('a', 64);

    // federation "f", stable caller "c", interaction kind "create", idempotency token 64 x 'a'.
    private static readonly string LedgerFrameHex =
        "00000001" + "66"
        + "00000001" + "63"
        + "00000006" + "637265617465"
        + "00000040" + string.Concat(Enumerable.Repeat("61", 64));

    [Fact]
    public void Ledger_FramesFederationCallerInteractionKindAndTokenInThatOrder()
    {
        byte[] frame = PlacementIdentityFrames.Ledger("f", "c", "create", Token);

        Convert.ToHexStringLower(frame).ShouldBe(LedgerFrameHex);
    }

    [Fact]
    public void Chain_FramesStreamChainKindAndSubjectFrameInThatOrder()
    {
        byte[] subject = Convert.FromHexString(LedgerFrameHex);

        byte[] ledger = PlacementIdentityFrames.Chain(EvidenceChainKind.Ledger, subject);
        byte[] assignment = PlacementIdentityFrames.Chain(EvidenceChainKind.Assignment, [0x01]);
        byte[] identity = PlacementIdentityFrames.Chain(EvidenceChainKind.Identity, [0x02]);

        Convert.ToHexStringLower(ledger).ShouldBe(
            "00000006" + "6c6564676572" + "00000006" + "6c6564676572" + "00000058" + LedgerFrameHex);
        Convert.ToHexStringLower(assignment).ShouldBe(
            "00000009" + "706c6163656d656e74" + "0000000a" + "61737369676e6d656e74" + "00000001" + "01");
        Convert.ToHexStringLower(identity).ShouldBe(
            "00000009" + "706c6163656d656e74" + "00000008" + "6964656e74697479" + "00000001" + "02");
    }

    [Fact]
    public void RecordKeyAndEvidenceHeadLock_AreKnownAnswersOverTheSameChainFrame()
    {
        var protector = new HmacPlacementKeyProtector(Key, KeyId);
        byte[] chain = PlacementIdentityFrames.Chain(EvidenceChainKind.Ledger, Convert.FromHexString(LedgerFrameHex));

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
        byte[] admitted = PlacementIdentityFrames.Ledger(configuredFederation, facts.StableCaller, facts.InteractionKind, facts.IdempotencyToken);
        string lookup = admission.ProtectLedgerLookup(admitted);
        PlacementLockKey applock = admission.ProtectLock(PlacementLockClass.Ledger, admitted);
        string persisted = JsonSerializer.Serialize(facts);

        // Recovery has the persisted facts and the configured federation identity, never the raw header.
        persisted.ShouldNotContain("order-2026-12-26/patient-42");
        LedgerReplayFacts restored = JsonSerializer.Deserialize<LedgerReplayFacts>(persisted)!;
        var recovery = new HmacPlacementKeyProtector(Key.ToArray(), KeyId);
        byte[] recovered = PlacementIdentityFrames.Ledger(configuredFederation, restored.StableCaller, restored.InteractionKind, restored.IdempotencyToken);

        recovery.ProtectLedgerLookup(recovered).ShouldBe(lookup);
        recovery.ProtectLock(PlacementLockClass.Ledger, recovered).ShouldBe(applock);
        Convert.ToHexStringLower(recovered).ShouldNotContain(Convert.ToHexStringLower(rawHeader));
    }

    [Fact]
    public void Ledger_RefusesARawHeaderOrEmptyFieldsInPlaceOfTheToken()
    {
        Should.Throw<ArgumentException>(() => PlacementIdentityFrames.Ledger("f", "c", "create", "order-2026-12-26/patient-42"));
        Should.Throw<ArgumentException>(() => PlacementIdentityFrames.Ledger("f", "c", "create", Token.ToUpperInvariant()));
        Should.Throw<ArgumentNullException>(() => PlacementIdentityFrames.Ledger("f", "c", "create", null!));
        Should.Throw<ArgumentException>(() => PlacementIdentityFrames.Ledger("", "c", "create", Token));
        Should.Throw<ArgumentException>(() => PlacementIdentityFrames.Ledger("f", "", "create", Token));
        Should.Throw<ArgumentException>(() => PlacementIdentityFrames.Ledger("f", "c", "", Token));
        Should.Throw<ArgumentException>(() => PlacementIdentityFrames.Ledger("f", "\ud800", "create", Token));
    }

    [Fact]
    public void Chain_RefusesAnEmptySubjectOrUndefinedKind()
    {
        Should.Throw<ArgumentException>(() => PlacementIdentityFrames.Chain(EvidenceChainKind.Ledger, []));
        Should.Throw<ArgumentOutOfRangeException>(() => PlacementIdentityFrames.Chain((EvidenceChainKind)0, [0x01]));
    }

    /// <summary>
    /// The ledger-identity part of the documented replay facts. The encrypted envelope is not defined yet, so this
    /// test-local shape stands in for it; federation is deliberately absent because it comes from configuration.
    /// </summary>
    private sealed record LedgerReplayFacts(string StableCaller, string InteractionKind, string IdempotencyToken);
}
