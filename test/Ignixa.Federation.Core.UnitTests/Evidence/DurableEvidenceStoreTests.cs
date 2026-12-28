using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>
/// The test-only durable evidence store keeps the <see cref="IEvidenceWriter"/> contract the commit sequence relies on:
/// create-only attempt paths, adoption of the same decision with the original bytes and receipt, refusal of a different
/// one, and the fault boundaries the unit-of-work tests inject.
/// </summary>
public sealed class DurableEvidenceStoreTests
{
    private static readonly Guid Activation = Guid.Parse("0e7d2c1b-6a59-4f48-8e37-2d1c0b9a8f76");
    private static readonly Guid Attempt = Guid.Parse("5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d");
    private static readonly string RecordKey = new('3', 64);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARecord_IsStoredUnderItsCanonicalName_AndReadsBackVerified()
    {
        var store = new DurableEvidenceStore();
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);

        EvidenceReceipt receipt = await store.AppendAsync(record, Ct);

        receipt.ShouldBe(EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Ledger, Convert.FromHexString(RecordKey), 1, receipt.ContentHash));
        (await store.ReadRecordAsync(receipt, Ct)).ShouldBe(record);
        await Should.ThrowAsync<PlacementUnavailableException>(() => store.ReadRecordAsync(new EvidenceReceipt(receipt.BlobName, new string('0', 64)), Ct));
    }

    // A retry of the same decision at another time adopts the original: its bytes, time and receipt.
    [Fact]
    public async Task TheSameDecisionAtAnotherTime_AdoptsTheOriginal()
    {
        var store = new DurableEvidenceStore();
        EvidenceReceipt original = await store.AppendAsync(Record(DateTimeOffset.UnixEpoch), Ct);

        EvidenceReceipt adopted = await store.AppendAsync(Record(DateTimeOffset.UnixEpoch.AddMinutes(5)), Ct);

        adopted.ShouldBe(original);
        (await store.ReadRecordAsync(adopted, Ct)).Utc.ShouldBe(DateTimeOffset.UnixEpoch);
    }

    // #118 follow-up: as production's writer does, a ledger record adopts only when it and the stored one
    // both carry the common ledger facts (fingerprint, caller scope, grant digest, interaction kind): an identical
    // retry missing any of them is refused, never adopted.
    [Theory]
    [InlineData("fingerprint")]
    [InlineData("callerScopeHash")]
    [InlineData("grantDigest")]
    [InlineData("interactionKind")]
    public async Task ALedgerRecordMissingACommonFact_IsNeverAdopted(string missing)
    {
        var store = new DurableEvidenceStore();
        await store.AppendAsync(Record(DateTimeOffset.UnixEpoch, without: missing), Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(() => store.AppendAsync(Record(DateTimeOffset.UnixEpoch.AddMinutes(5), without: missing), Ct));
    }

    [Fact]
    public async Task ADifferentDecisionAtTheSamePath_IsRefused()
    {
        var store = new DurableEvidenceStore();
        await store.AppendAsync(Record(DateTimeOffset.UnixEpoch), Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(() => store.AppendAsync(Record(DateTimeOffset.UnixEpoch, epoch: 9), Ct));
    }

    // A lost response leaves the bytes durable; the retry adopts them.
    [Fact]
    public async Task ALostRecordResponse_LeavesItDurable_AndTheRetryAdoptsIt()
    {
        var store = new DurableEvidenceStore();
        store.FailNext(DurableEvidenceStore.Boundary.Record, DurableEvidenceStore.Fault.LoseResponse);

        await Should.ThrowAsync<PlacementUnavailableException>(() => store.AppendAsync(Record(DateTimeOffset.UnixEpoch), Ct));
        EvidenceReceipt retried = await store.AppendAsync(Record(DateTimeOffset.UnixEpoch.AddSeconds(1)), Ct);

        (await store.ReadRecordAsync(retried, Ct)).Utc.ShouldBe(DateTimeOffset.UnixEpoch);
        store.Count(DurableEvidenceStore.Boundary.Record).ShouldBe(1);
    }

    [Fact]
    public async Task AFailureBeforeTheWrite_WritesNothing()
    {
        var store = new DurableEvidenceStore();
        store.FailNext(DurableEvidenceStore.Boundary.Record, DurableEvidenceStore.Fault.FailBeforeWrite);

        await Should.ThrowAsync<PlacementUnavailableException>(() => store.AppendAsync(Record(DateTimeOffset.UnixEpoch), Ct));

        store.Count(DurableEvidenceStore.Boundary.Record).ShouldBe(0);
    }

    [Fact]
    public async Task AManifest_IsCreateOnly_ReadsBack_AndAdoptsOnlyAnIdenticalOne()
    {
        var store = new DurableEvidenceStore();
        EvidenceManifest manifest = await ManifestAsync(store);

        ManifestReceipt receipt = await store.AppendManifestAsync(manifest, Ct);

        (await store.AppendManifestAsync(manifest, Ct)).ShouldBe(receipt);
        (await store.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull().Receipt.ShouldBe(receipt);
        (await store.GetManifestAsync(Guid.NewGuid(), Ct)).ShouldBeNull();
        EvidenceManifest other = new(Attempt, Activation, new string('b', 64), manifest.Members, manifest.AffectedKeys.Keys, []);
        await Should.ThrowAsync<PlacementUnavailableException>(() => store.AppendManifestAsync(other, Ct));
    }

    [Fact]
    public async Task AnUnavailableManifest_Throws_AndIsNeverAbsence()
    {
        var store = new DurableEvidenceStore();
        await store.AppendManifestAsync(await ManifestAsync(store), Ct);
        store.FailNext(DurableEvidenceStore.Boundary.Manifest, DurableEvidenceStore.Fault.Unavailable);

        await Should.ThrowAsync<PlacementUnavailableException>(() => store.GetManifestAsync(Attempt, Ct));
    }

    // Verifying a seal reads its manifest, so a pending manifest fault fails it, as it fails GetManifestAsync, and is
    // consumed by that read.
    [Fact]
    public async Task AnUnavailableManifest_FailsSealVerification_AndIsConsumed()
    {
        var store = new DurableEvidenceStore();
        EvidenceManifest manifest = await ManifestAsync(store);
        ManifestReceipt manifestReceipt = await store.AppendManifestAsync(manifest, Ct);
        await store.AppendSealAsync(new CommitSeal(manifest, manifestReceipt, VersionRange.Empty(Activation)), Ct);
        store.FailNext(DurableEvidenceStore.Boundary.Manifest, DurableEvidenceStore.Fault.Unavailable);

        await Should.ThrowAsync<PlacementUnavailableException>(() => store.VerifySealAsync(Attempt, Ct));

        (await store.VerifySealAsync(Attempt, Ct)).ShouldNotBeNull().Seal.Manifest.ShouldBe(manifestReceipt);
        (await store.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull().Receipt.ShouldBe(manifestReceipt);
    }

    // A seal holds no time, so a retry after a lost response writes the same bytes and adopts the original receipt.
    [Fact]
    public async Task ALostSealResponse_IsAdopted_NotDuplicated()
    {
        var store = new DurableEvidenceStore();
        EvidenceManifest manifest = await ManifestAsync(store);
        ManifestReceipt manifestReceipt = await store.AppendManifestAsync(manifest, Ct);
        var seal = new CommitSeal(manifest, manifestReceipt, VersionRange.Empty(Activation));
        store.FailNext(DurableEvidenceStore.Boundary.Seal, DurableEvidenceStore.Fault.LoseResponse);

        await Should.ThrowAsync<PlacementUnavailableException>(() => store.AppendSealAsync(seal, Ct));
        SealReceipt original = (await store.VerifySealAsync(Attempt, Ct)).ShouldNotBeNull();
        byte[] originalBytes = store.SealBytes(Attempt).ShouldNotBeNull();
        SealReceipt adopted = await store.AppendSealAsync(seal, Ct);

        adopted.ShouldBe(original);
        original.ContentHash.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(seal.Encode())));
        store.SealBytes(Attempt).ShouldBe(originalBytes);
        store.Count(DurableEvidenceStore.Boundary.Seal).ShouldBe(1);
        store.Writes(DurableEvidenceStore.Boundary.Seal).ShouldBe(1, "the retry adopted; it wrote nothing");
        (await store.VerifySealAsync(Guid.NewGuid(), Ct)).ShouldBeNull();
    }

    // A seal verifies against the manifest it names; once that manifest is gone or holds other bytes, the seal is
    // invalid evidence, which fails closed and is never absence.
    [Theory]
    [InlineData("lost")]
    [InlineData("altered")]
    public async Task ASealWhoseManifestNoLongerVerifies_FailsClosed(string damage)
    {
        var store = new DurableEvidenceStore();
        EvidenceManifest manifest = await ManifestAsync(store);
        ManifestReceipt manifestReceipt = await store.AppendManifestAsync(manifest, Ct);
        await store.AppendSealAsync(new CommitSeal(manifest, manifestReceipt, VersionRange.Empty(Activation)), Ct);

        if (damage == "lost")
        {
            store.LoseManifest(Attempt);
        }
        else
        {
            // The replacement manifest still verifies under its own bytes, so only the seal's stored manifest hash refuses it.
            store.AlterManifestHash(Attempt);
            (await store.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull().Receipt.ShouldNotBe(manifestReceipt);
        }

        await Should.ThrowAsync<PlacementUnavailableException>(() => store.VerifySealAsync(Attempt, Ct));
    }

    // An injected append fault applies to the next append whether it would write or adopt: a retry that finds its path
    // taken fails with the fault and rewrites nothing, and the fault is consumed, so a later retry adopts the original.
    [Theory]
    [InlineData(nameof(DurableEvidenceStore.Boundary.Record), nameof(DurableEvidenceStore.Fault.FailBeforeWrite))]
    [InlineData(nameof(DurableEvidenceStore.Boundary.Record), nameof(DurableEvidenceStore.Fault.LoseResponse))]
    [InlineData(nameof(DurableEvidenceStore.Boundary.Manifest), nameof(DurableEvidenceStore.Fault.FailBeforeWrite))]
    [InlineData(nameof(DurableEvidenceStore.Boundary.Manifest), nameof(DurableEvidenceStore.Fault.LoseResponse))]
    [InlineData(nameof(DurableEvidenceStore.Boundary.Seal), nameof(DurableEvidenceStore.Fault.FailBeforeWrite))]
    [InlineData(nameof(DurableEvidenceStore.Boundary.Seal), nameof(DurableEvidenceStore.Fault.LoseResponse))]
    public async Task AnAppendFault_FailsARetryThatWouldAdopt_ThenALaterRetryAdopts(string boundaryName, string faultName)
    {
        var boundary = Enum.Parse<DurableEvidenceStore.Boundary>(boundaryName);
        var store = new DurableEvidenceStore();
        EvidenceManifest manifest = await ManifestAsync(store);
        ManifestReceipt manifestReceipt = await store.AppendManifestAsync(manifest, Ct);
        var seal = new CommitSeal(manifest, manifestReceipt, VersionRange.Empty(Activation));
        SealReceipt sealReceipt = await store.AppendSealAsync(seal, Ct);
        object original = boundary switch
        {
            DurableEvidenceStore.Boundary.Record => manifest.Members[0].Receipt,
            DurableEvidenceStore.Boundary.Manifest => manifestReceipt,
            _ => sealReceipt,
        };
        Func<Task<object>> retry = boundary switch
        {
            DurableEvidenceStore.Boundary.Record => async () => await store.AppendAsync(Record(DateTimeOffset.UnixEpoch.AddMinutes(5)), Ct),
            DurableEvidenceStore.Boundary.Manifest => async () => await store.AppendManifestAsync(manifest, Ct),
            _ => async () => await store.AppendSealAsync(seal, Ct),
        };
        int writes = store.Writes(boundary);
        store.FailNext(boundary, Enum.Parse<DurableEvidenceStore.Fault>(faultName));

        await Should.ThrowAsync<PlacementUnavailableException>(retry);
        store.Writes(boundary).ShouldBe(writes, "the failed retry rewrote nothing");

        (await retry()).ShouldBe(original);
        store.Writes(boundary).ShouldBe(writes, "the later retry adopted; it wrote nothing");
    }

    // #118: a ClaimFacts record adopts only the frozen bytes. A stored blob that is not the candidate's payload (a reseal
    // of the same facts included) is refused; a lost response with the frozen bytes adopts and keeps the original.
    [Fact]
    public async Task AClaimFactsBlobThatIsNotTheFrozenPayload_IsRefused()
    {
        var store = new DurableEvidenceStore();
        await store.AppendAsync(ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3)), Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(
            () => store.AppendAsync(ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 4)), Ct));
    }

    [Fact]
    public async Task ALostClaimFactsResponse_WithTheFrozenBytes_AdoptsAndKeepsTheOriginal()
    {
        var store = new DurableEvidenceStore();
        store.FailNext(DurableEvidenceStore.Boundary.Record, DurableEvidenceStore.Fault.LoseResponse);
        await Should.ThrowAsync<PlacementUnavailableException>(() => store.AppendAsync(ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3)), Ct));

        EvidenceReceipt adopted = await store.AppendAsync(ClaimFactsRecord(DateTimeOffset.UnixEpoch.AddMinutes(5), Payload(1, 2, 3)), Ct);

        EvidenceRecord stored = await store.ReadRecordAsync(adopted, Ct);
        stored.Utc.ShouldBe(DateTimeOffset.UnixEpoch, "the original bytes and time are kept");
        stored.Payload.ShouldBe(Payload(1, 2, 3));
        store.Count(DurableEvidenceStore.Boundary.Record).ShouldBe(1);
    }

    private static EvidenceRecord ClaimFactsRecord(DateTimeOffset utc, ProtectedPayload payload) =>
        new(
            new EvidenceDraft(
                EvidenceStream.Ledger, RecordKey, EvidenceTransitions.ClaimFacts, new Target(ShardAlias.Parse("k7q2"), 3, 7), Activation, 1, utc,
                LedgerFacts(), payload),
            Attempt,
            new string('0', 64));

    // The common facts every ledger record carries (IEvidenceWriter: a missing or different one never adopts), plus the
    // unit binding.
    private static Dictionary<string, string> LedgerFacts(string? without = null)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unitBinding"] = new string('a', 64),
            ["fingerprint"] = new string('b', 64),
            ["callerScopeHash"] = new string('c', 64),
            ["grantDigest"] = new string('d', 64),
            ["interactionKind"] = "update",
        };
        if (without is not null)
        {
            facts.Remove(without);
        }

        return facts;
    }

    // A payload over fixed ciphertext bytes, under key version 1.
    private static ProtectedPayload Payload(params byte[] ciphertext) => ProtectedPayload.Seal(new FixedCiphertext(ciphertext), 1, new byte[ciphertext.Length], []);

    private sealed class FixedCiphertext(byte[] ciphertext) : Ignixa.Federation.Core.Ledger.IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => [.. ciphertext];

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw new NotSupportedException();
    }

    private static EvidenceRecord Record(DateTimeOffset utc, long epoch = 7, string? without = null) =>
        new EvidenceDraft(
            EvidenceStream.Ledger,
            RecordKey,
            EvidenceTransitions.Claimed,
            new Target(ShardAlias.Parse("k7q2"), 3, epoch),
            Activation,
            1,
            utc,
            LedgerFacts(without)).Bind(Attempt, predecessor: null);

    private static async Task<EvidenceManifest> ManifestAsync(DurableEvidenceStore store)
    {
        EvidenceReceipt member = await store.AppendAsync(Record(DateTimeOffset.UnixEpoch), Ct);
        PlacementLockKey key = PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Ledger, new string('4', 64), "federation-key-1");
        return new EvidenceManifest(Attempt, Activation, new string('a', 64), [new ManifestMember(member, predecessor: null)], [key], []);
    }
}
