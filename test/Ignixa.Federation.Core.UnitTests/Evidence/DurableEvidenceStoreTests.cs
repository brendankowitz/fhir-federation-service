using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Evidence.EvidenceWriterFixtures;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>
/// What only the test-only durable evidence store has: its fault injection (<see cref="DurableEvidenceStore.FailNext"/>)
/// and its damage hooks. The behaviour every <see cref="IEvidenceWriter"/> shares is in <see cref="EvidenceWriterContract"/>,
/// which <see cref="DurableEvidenceStoreContractTests"/> runs over this store.
/// </summary>
public sealed class DurableEvidenceStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    public async Task AnUnavailableManifest_Throws_AndIsNeverAbsence()
    {
        var store = new DurableEvidenceStore();
        await store.AppendManifestAsync(await ManifestAsync(store, Ct), Ct);
        store.FailNext(DurableEvidenceStore.Boundary.Manifest, DurableEvidenceStore.Fault.Unavailable);

        await Should.ThrowAsync<PlacementUnavailableException>(() => store.GetManifestAsync(Attempt, Ct));
    }

    // Verifying a seal reads its manifest, so a pending manifest fault fails it, as it fails GetManifestAsync, and is
    // consumed by that read.
    [Fact]
    public async Task AnUnavailableManifest_FailsSealVerification_AndIsConsumed()
    {
        var store = new DurableEvidenceStore();
        EvidenceManifest manifest = await ManifestAsync(store, Ct);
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
        EvidenceManifest manifest = await ManifestAsync(store, Ct);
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
    // invalid evidence, which fails closed and is never absence. This fake-only copy deliberately covers the
    // LoseManifest/AlterManifestHash hooks that CommitSequenceTests rely on; the contract has its own OverwriteAsync copy.
    [Theory]
    [InlineData("lost")]
    [InlineData("altered")]
    public async Task ASealWhoseManifestNoLongerVerifies_FailsClosed(string damage)
    {
        var store = new DurableEvidenceStore();
        EvidenceManifest manifest = await ManifestAsync(store, Ct);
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
        EvidenceManifest manifest = await ManifestAsync(store, Ct);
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
}
