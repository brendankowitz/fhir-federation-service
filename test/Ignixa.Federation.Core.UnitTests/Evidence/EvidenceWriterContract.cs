using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Evidence.EvidenceWriterFixtures;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>
/// The observable behaviour every <see cref="IEvidenceWriter"/> must have: create-only attempt paths, adoption of the
/// same decision with the original bytes and receipt, refusal of a different one, and fail-closed reads of bytes that are
/// not valid evidence. A subclass supplies the writer and a way to put raw bytes in its store, and runs these over its
/// implementation: the in-memory fake (<c>DurableEvidenceStoreContractTests</c>), and a real Blob store in its own test project.
/// </summary>
/// <remarks>
/// <para>
/// A lost response needs no fault injection here. Its observable effect is that the bytes already exist, so these tests
/// put them there with <see cref="OverwriteAsync"/> and then append, which must adopt. Tests that inject faults belong to
/// the implementation that can inject them.
/// </para>
/// <para>
/// The suite uses only Core's public API, xunit and Shouldly, so another test project can link this file and
/// <c>EvidenceWriterFixtures.cs</c> with a Compile Link.
/// </para>
/// </remarks>
public abstract class EvidenceWriterContract
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Creates the writer under test. Each test calls it once; the writer and <see cref="OverwriteAsync"/> share one store,
    /// which starts empty.
    /// </summary>
    protected abstract IEvidenceWriter CreateWriter();

    /// <summary>
    /// Puts raw bytes under <paramref name="blobName"/> in the store behind <see cref="CreateWriter"/>, replacing any bytes there
    /// and bypassing the writer: it simulates an earlier write whose response was lost, or storage corruption. The name is the
    /// <c>BlobName</c> of a record, manifest or seal receipt. The bytes are not checked.
    /// </summary>
    protected abstract Task OverwriteAsync(string blobName, byte[] bytes);

    [Fact]
    public async Task ARecord_IsStoredUnderItsCanonicalName_AndReadsBackVerified()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);

        EvidenceReceipt receipt = await writer.AppendAsync(record, Ct);

        receipt.ShouldBe(EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Ledger, Convert.FromHexString(RecordKey), 1, receipt.ContentHash));
        (await writer.ReadRecordAsync(receipt, Ct)).ShouldBe(record);
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.ReadRecordAsync(new EvidenceReceipt(receipt.BlobName, new string('0', 64)), Ct));
    }

    [Fact]
    public async Task ARecordAppendedAgain_ReturnsTheSameReceipt()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = await writer.AppendAsync(record, Ct);

        (await writer.AppendAsync(record, Ct)).ShouldBe(receipt);

        (await writer.ReadRecordAsync(receipt, Ct)).ShouldBe(record);
    }

    // A retry of the same decision at another time adopts the original: its bytes, time and receipt.
    [Fact]
    public async Task TheSameDecisionAtAnotherTime_AdoptsTheOriginal()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceReceipt original = await writer.AppendAsync(Record(DateTimeOffset.UnixEpoch), Ct);

        EvidenceReceipt adopted = await writer.AppendAsync(Record(DateTimeOffset.UnixEpoch.AddMinutes(5)), Ct);

        adopted.ShouldBe(original);
        (await writer.ReadRecordAsync(adopted, Ct)).Utc.ShouldBe(DateTimeOffset.UnixEpoch);
    }

    // #118 follow-up: a ledger record adopts only when it and the stored one both carry the common ledger facts
    // (fingerprint, caller scope, grant digest, interaction kind): an identical retry missing any of them is refused,
    // never adopted.
    [Theory]
    [InlineData("fingerprint")]
    [InlineData("callerScopeHash")]
    [InlineData("grantDigest")]
    [InlineData("interactionKind")]
    public async Task ALedgerRecordMissingACommonFact_IsNeverAdopted(string missing)
    {
        IEvidenceWriter writer = CreateWriter();
        await writer.AppendAsync(Record(DateTimeOffset.UnixEpoch, without: missing), Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendAsync(Record(DateTimeOffset.UnixEpoch.AddMinutes(5), without: missing), Ct));
    }

    [Fact]
    public async Task ADifferentDecisionAtTheSamePath_IsRefused()
    {
        IEvidenceWriter writer = CreateWriter();
        await writer.AppendAsync(Record(DateTimeOffset.UnixEpoch), Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendAsync(Record(DateTimeOffset.UnixEpoch, epoch: 9), Ct));
    }

    // A lost response leaves the bytes durable; the retry adopts them, keeping their time.
    [Fact]
    public async Task ARecordWhoseBytesAlreadyExist_IsAdopted()
    {
        IEvidenceWriter writer = CreateWriter();
        byte[] bytes = Record(DateTimeOffset.UnixEpoch).Encode();
        EvidenceReceipt stored = ReceiptOf(bytes);
        await OverwriteAsync(stored.BlobName, bytes);

        EvidenceReceipt retried = await writer.AppendAsync(Record(DateTimeOffset.UnixEpoch.AddSeconds(1)), Ct);

        retried.ShouldBe(stored);
        (await writer.ReadRecordAsync(retried, Ct)).Utc.ShouldBe(DateTimeOffset.UnixEpoch);
    }

    // Bytes at a record's path that are not valid evidence are never adopted, replaced or read as the record.
    [Fact]
    public async Task ARecordWhoseStoredBytesAreCorrupt_FailsClosed()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = await writer.AppendAsync(record, Ct);
        await OverwriteAsync(receipt.BlobName, Encoding.UTF8.GetBytes("not a record"));

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.ReadRecordAsync(receipt, Ct));
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendAsync(record, Ct));
    }

    // #118: a ClaimFacts record adopts only the frozen bytes. A stored blob that is not the candidate's payload (a reseal
    // of the same facts included) is refused; a lost response with the frozen bytes adopts and keeps the original.
    [Fact]
    public async Task AClaimFactsBlobThatIsNotTheFrozenPayload_IsRefused()
    {
        IEvidenceWriter writer = CreateWriter();
        await writer.AppendAsync(ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3)), Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(
            () => writer.AppendAsync(ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 4)), Ct));
    }

    [Fact]
    public async Task AClaimFactsBlobWithTheFrozenBytesAlreadyStored_AdoptsAndKeepsTheOriginal()
    {
        IEvidenceWriter writer = CreateWriter();
        byte[] bytes = ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3)).Encode();
        await OverwriteAsync(ReceiptOf(bytes).BlobName, bytes);

        EvidenceReceipt adopted = await writer.AppendAsync(ClaimFactsRecord(DateTimeOffset.UnixEpoch.AddMinutes(5), Payload(1, 2, 3)), Ct);

        EvidenceRecord stored = await writer.ReadRecordAsync(adopted, Ct);
        stored.Utc.ShouldBe(DateTimeOffset.UnixEpoch, "the original bytes and time are kept");
        stored.Payload.ShouldBe(Payload(1, 2, 3));
    }

    [Fact]
    public async Task AManifest_IsCreateOnly_ReadsBack_AndAdoptsOnlyAnIdenticalOne()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceManifest manifest = await ManifestAsync(writer, Ct);

        ManifestReceipt receipt = await writer.AppendManifestAsync(manifest, Ct);

        (await writer.AppendManifestAsync(manifest, Ct)).ShouldBe(receipt);
        (await writer.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull().Receipt.ShouldBe(receipt);
        (await writer.GetManifestAsync(Guid.NewGuid(), Ct)).ShouldBeNull();
        EvidenceManifest other = new(Attempt, Activation, new string('b', 64), manifest.Members, manifest.AffectedKeys.Keys, []);
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendManifestAsync(other, Ct));
    }

    // A lost manifest response leaves its bytes durable; the retry adopts them and returns their receipt.
    [Fact]
    public async Task AManifestWhoseBytesAlreadyExist_IsAdopted()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceManifest manifest = await ManifestAsync(writer, Ct);
        byte[] bytes = manifest.Encode();
        var stored = new ManifestReceipt(Attempt, HashOf(bytes));
        await OverwriteAsync(stored.BlobName, bytes);

        (await writer.AppendManifestAsync(manifest, Ct)).ShouldBe(stored);

        (await writer.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull().Receipt.ShouldBe(stored);
    }

    // Bytes that are not a valid manifest are unavailable evidence: a read throws rather than reporting absence, and an
    // append never adopts or replaces them.
    [Fact]
    public async Task AManifestWhoseStoredBytesAreMalformed_Throws_AndIsNeverAbsence()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceManifest manifest = await ManifestAsync(writer, Ct);
        ManifestReceipt receipt = await writer.AppendManifestAsync(manifest, Ct);
        await OverwriteAsync(receipt.BlobName, Encoding.UTF8.GetBytes("not a manifest"));

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.GetManifestAsync(Attempt, Ct));
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendManifestAsync(manifest, Ct));
    }

    [Fact]
    public async Task ASeal_IsCreateOnly_AndVerifiesAgainstItsManifest()
    {
        IEvidenceWriter writer = CreateWriter();
        (CommitSeal seal, ManifestReceipt manifestReceipt) = await SealedManifestAsync(writer);

        SealReceipt receipt = await writer.AppendSealAsync(seal, Ct);

        receipt.ContentHash.ShouldBe(HashOf(seal.Encode()));
        (await writer.AppendSealAsync(seal, Ct)).ShouldBe(receipt);
        (await writer.VerifySealAsync(Attempt, Ct)).ShouldNotBeNull().ShouldBe(receipt);
        receipt.Seal.Manifest.ShouldBe(manifestReceipt);
        (await writer.VerifySealAsync(Guid.NewGuid(), Ct)).ShouldBeNull();
    }

    // A seal holds no time, so a retry after a lost response writes the same bytes and adopts the original receipt.
    [Fact]
    public async Task ASealWhoseBytesAlreadyExist_IsAdopted()
    {
        IEvidenceWriter writer = CreateWriter();
        (CommitSeal seal, _) = await SealedManifestAsync(writer);
        byte[] bytes = seal.Encode();
        await OverwriteAsync(new SealReceipt(seal, HashOf(bytes)).BlobName, bytes);
        SealReceipt original = (await writer.VerifySealAsync(Attempt, Ct)).ShouldNotBeNull();

        SealReceipt adopted = await writer.AppendSealAsync(seal, Ct);

        adopted.ShouldBe(original);
        original.ContentHash.ShouldBe(HashOf(bytes));
        (await writer.VerifySealAsync(Attempt, Ct)).ShouldBe(original);
        (await writer.VerifySealAsync(Guid.NewGuid(), Ct)).ShouldBeNull();
    }

    // Every seal of one manifest encodes to the same bytes, so a different valid seal at the path is one for another
    // manifest of the same attempt. It is a well-formed seal, yet not this one: the append refuses it rather than adopting
    // it, and leaves it in place.
    [Fact]
    public async Task ADifferentValidSealAtTheSealPath_IsRefused()
    {
        IEvidenceWriter writer = CreateWriter();
        (CommitSeal seal, _) = await SealedManifestAsync(writer);
        EvidenceManifest manifest = await ManifestAsync(writer, Ct);
        string binding = (manifest.UnitBinding[0] == '0' ? "1" : "0") + manifest.UnitBinding[1..];
        var other = new EvidenceManifest(Attempt, Activation, binding, manifest.Members, manifest.AffectedKeys.Keys, manifest.Dependencies);
        var otherSeal = new CommitSeal(other, new ManifestReceipt(Attempt, HashOf(other.Encode())), VersionRange.Empty(Activation));
        byte[] otherBytes = otherSeal.Encode();
        otherBytes.ShouldNotBe(seal.Encode());
        await OverwriteAsync(new SealReceipt(otherSeal, HashOf(otherBytes)).BlobName, otherBytes);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendSealAsync(seal, Ct));
    }

    // Bytes that are not a valid seal are unavailable evidence: verification throws rather than reporting absence, and an
    // append never adopts or replaces them.
    [Fact]
    public async Task ASealWhoseStoredBytesAreCorrupt_FailsClosed()
    {
        IEvidenceWriter writer = CreateWriter();
        (CommitSeal seal, _) = await SealedManifestAsync(writer);
        SealReceipt receipt = await writer.AppendSealAsync(seal, Ct);
        await OverwriteAsync(receipt.BlobName, Encoding.UTF8.GetBytes("not a seal"));

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.VerifySealAsync(Attempt, Ct));
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendSealAsync(seal, Ct));
    }

    // A seal verifies against the manifest it names; once that manifest is not there or holds other bytes, the seal is
    // invalid evidence, which fails closed and is never absence. A seal whose manifest is not there is one whose manifest
    // was never appended, which is how a store that holds only the seal's bytes looks.
    [Theory]
    [InlineData("missing")]
    [InlineData("altered")]
    public async Task ASealWhoseManifestNoLongerVerifies_FailsClosed(string damage)
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceManifest manifest = await ManifestAsync(writer, Ct);
        var manifestReceipt = new ManifestReceipt(Attempt, HashOf(manifest.Encode()));
        var seal = new CommitSeal(manifest, manifestReceipt, VersionRange.Empty(Activation));
        byte[] sealBytes = seal.Encode();

        if (damage == "missing")
        {
            await OverwriteAsync(new SealReceipt(seal, HashOf(sealBytes)).BlobName, sealBytes);
        }
        else
        {
            await writer.AppendManifestAsync(manifest, Ct);
            await writer.AppendSealAsync(seal, Ct);

            // The replacement manifest still verifies under its own bytes, so only the seal's recorded manifest hash refuses it.
            string binding = (manifest.UnitBinding[0] == '0' ? "1" : "0") + manifest.UnitBinding[1..];
            await OverwriteAsync(
                manifestReceipt.BlobName,
                new EvidenceManifest(Attempt, Activation, binding, manifest.Members, manifest.AffectedKeys.Keys, manifest.Dependencies).Encode());
            (await writer.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull().Receipt.ShouldNotBe(manifestReceipt);
        }

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.VerifySealAsync(Attempt, Ct));
    }

    private static async Task<(CommitSeal Seal, ManifestReceipt ManifestReceipt)> SealedManifestAsync(IEvidenceWriter writer)
    {
        EvidenceManifest manifest = await ManifestAsync(writer, Ct);
        ManifestReceipt manifestReceipt = await writer.AppendManifestAsync(manifest, Ct);
        return (new CommitSeal(manifest, manifestReceipt, VersionRange.Empty(Activation)), manifestReceipt);
    }

    // The receipt a record of these bytes would have at the fixture record's path.
    private static EvidenceReceipt ReceiptOf(byte[] bytes) =>
        EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Ledger, Convert.FromHexString(RecordKey), 1, HashOf(bytes));

    private static string HashOf(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
