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
/// not valid evidence. A subclass supplies the writer and a way to put and read raw bytes in its store, and runs these over its
/// implementation: the in-memory fake (<c>DurableEvidenceStoreContractTests</c>), and a real Blob store in its own test project.
/// </summary>
/// <remarks>
/// <para>
/// A lost response needs no fault injection here. Its observable effect is that the bytes already exist, so these tests
/// put them there with <see cref="OverwriteAsync"/> and then append, which must adopt. Tests that inject faults belong to
/// the implementation that can inject them.
/// </para>
/// <para>
/// A refused append or a failed read must leave the stored bytes exactly as they were. Another read through the writer
/// cannot show that once the bytes are not valid evidence (it fails either way), and an append of the original can repair
/// a deleted path, so these tests check survival with <see cref="ReadRawAsync"/>, the raw read beside
/// <see cref="OverwriteAsync"/>, before anything that could repair it.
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

    /// <summary>
    /// Reads the raw bytes stored under <paramref name="blobName"/> in the store behind <see cref="CreateWriter"/>, bypassing
    /// the writer, or returns <see langword="null"/> when nothing is there: the read counterpart of <see cref="OverwriteAsync"/>,
    /// taking the same names. The bytes are returned exactly as stored and are not checked.
    /// </summary>
    protected abstract Task<byte[]?> ReadRawAsync(string blobName);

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

    // #118 follow-up and #162: a ledger record adopts only when it and the stored one both carry the unit binding and the
    // common ledger facts (fingerprint, caller scope, grant digest, interaction kind): an identical retry missing any of
    // them is refused, never adopted, and the stored original is untouched.
    [Theory]
    [InlineData(EvidenceRecord.UnitBindingFact)]
    [InlineData("fingerprint")]
    [InlineData("callerScopeHash")]
    [InlineData("grantDigest")]
    [InlineData("interactionKind")]
    public async Task ALedgerRecordMissingACommonFact_IsNeverAdopted(string missing)
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceRecord original = Record(DateTimeOffset.UnixEpoch, without: missing);
        EvidenceReceipt receipt = await writer.AppendAsync(original, Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendAsync(Record(DateTimeOffset.UnixEpoch.AddMinutes(5), without: missing), Ct));

        await AssertRecordUntouchedAsync(writer, original, receipt);
    }

    // #162: every record adopts only when both carry a non-empty unit binding, placement-stream ones as well as ledger ones.
    // A placement record's bytes are already durable (a lost response), and a retry of it at another time is appended: the
    // complete record adopts the stored one, its receipt and time...
    [Fact]
    public async Task APlacementRecordWithItsUnitBinding_WhoseBytesAlreadyExist_IsAdopted()
    {
        IEvidenceWriter writer = CreateWriter();
        Dictionary<string, string> facts = PlacementFacts(new string('a', 64));
        (EvidenceReceipt stored, byte[] bytes) = await SeedPlacementRecordAsync(facts);

        EvidenceReceipt adopted = await writer.AppendAsync(PlacementRecord(DateTimeOffset.UnixEpoch.AddMinutes(5), facts: facts), Ct);

        adopted.ShouldBe(stored);
        (await writer.ReadRecordAsync(adopted, Ct)).Utc.ShouldBe(DateTimeOffset.UnixEpoch);
        (await ReadRawAsync(stored.BlobName)).ShouldBe(bytes);
    }

    // ...while the otherwise identical record without the binding, or with it empty, is refused, never adopted, and its
    // bytes stay at the path.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task APlacementRecordWithoutAUnitBinding_IsNeverAdopted_AndItsBytesSurvive(string? binding)
    {
        IEvidenceWriter writer = CreateWriter();
        Dictionary<string, string> facts = PlacementFacts(binding);
        (EvidenceReceipt stored, byte[] bytes) = await SeedPlacementRecordAsync(facts);

        await Should.ThrowAsync<PlacementUnavailableException>(
            () => writer.AppendAsync(PlacementRecord(DateTimeOffset.UnixEpoch.AddMinutes(5), facts: facts), Ct));

        (await ReadRawAsync(stored.BlobName)).ShouldBe(bytes);
    }

    // A placement record's facts: only the unit binding with this value, or no facts at all when it is null.
    private static Dictionary<string, string> PlacementFacts(string? binding) =>
        binding is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal) { [EvidenceRecord.UnitBindingFact] = binding };

    // Puts the bytes of the placement record with these facts, at the epoch, at its own path, as a lost response leaves them.
    private async Task<(EvidenceReceipt Stored, byte[] Bytes)> SeedPlacementRecordAsync(Dictionary<string, string> facts)
    {
        EvidenceRecord record = PlacementRecord(DateTimeOffset.UnixEpoch, facts: facts);
        byte[] bytes = record.Encode();
        EvidenceReceipt stored = PathOf(record, bytes);
        await OverwriteAsync(stored.BlobName, bytes);
        return (stored, bytes);
    }

    [Fact]
    public async Task ADifferentDecisionAtTheSamePath_IsRefused()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceRecord original = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = await writer.AppendAsync(original, Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendAsync(Record(DateTimeOffset.UnixEpoch, epoch: 9), Ct));

        await AssertRecordUntouchedAsync(writer, original, receipt);
        (await writer.AppendAsync(original, Ct)).ShouldBe(receipt);
    }

    // The path is create-only for any one difference in what the record decides: with everything else the same, each of
    // these is refused and the original reads back as it was. (A payload's key version is the next test.)
    [Theory]
    [InlineData("transition")]
    [InlineData("activation")]
    [InlineData("predecessor")]
    [InlineData("alias")]
    [InlineData("generation")]
    [InlineData("epoch")]
    [InlineData("extraFact")]
    [InlineData(EvidenceRecord.UnitBindingFact)]
    [InlineData("fingerprint")]
    [InlineData("callerScopeHash")]
    [InlineData("grantDigest")]
    [InlineData("interactionKind")]
    public async Task ARecordThatDiffersInOneField_IsRefused_AndTheOriginalSurvives(string change)
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceRecord original = LedgerSuccessor(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = await writer.AppendAsync(original, Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendAsync(LedgerSuccessor(DateTimeOffset.UnixEpoch, change), Ct));

        await AssertRecordUntouchedAsync(writer, original, receipt);
        (await writer.AppendAsync(original, Ct)).ShouldBe(receipt);
    }

    // The same for the one field that only a ClaimFacts record has: the key version its payload is sealed under.
    [Fact]
    public async Task AClaimFactsPayloadUnderAnotherKeyVersion_IsRefused_AndTheOriginalSurvives()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceRecord original = ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3));
        EvidenceReceipt receipt = await writer.AppendAsync(original, Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(
            () => writer.AppendAsync(ClaimFactsRecord(DateTimeOffset.UnixEpoch, PayloadAt(2, 1, 2, 3)), Ct));

        await AssertRecordUntouchedAsync(writer, original, receipt);
        (await writer.ReadRecordAsync(receipt, Ct)).Payload.ShouldBe(Payload(1, 2, 3));
        (await writer.AppendAsync(original, Ct)).ShouldBe(receipt);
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

    // Bytes at a record's path that are not valid evidence are never adopted, replaced or read as the record: each failure
    // leaves exactly those bytes at the path.
    [Fact]
    public async Task ARecordWhoseStoredBytesAreCorrupt_FailsClosed()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceRecord record = Record(DateTimeOffset.UnixEpoch);
        EvidenceReceipt receipt = await writer.AppendAsync(record, Ct);
        byte[] corrupt = Encoding.UTF8.GetBytes("not a record");
        await OverwriteAsync(receipt.BlobName, corrupt);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.ReadRecordAsync(receipt, Ct));
        (await ReadRawAsync(receipt.BlobName)).ShouldBe(corrupt);
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendAsync(record, Ct));
        (await ReadRawAsync(receipt.BlobName)).ShouldBe(corrupt);
    }

    // #118: a ClaimFacts record adopts only the frozen bytes. A stored blob that is not the candidate's payload (a reseal
    // of the same facts included) is refused; a lost response with the frozen bytes adopts and keeps the original.
    [Fact]
    public async Task AClaimFactsBlobThatIsNotTheFrozenPayload_IsRefused()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceRecord original = ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3));
        EvidenceReceipt receipt = await writer.AppendAsync(original, Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(
            () => writer.AppendAsync(ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 4)), Ct));

        await AssertRecordUntouchedAsync(writer, original, receipt);
        (await writer.ReadRecordAsync(receipt, Ct)).Payload.ShouldBe(Payload(1, 2, 3));
        (await writer.AppendAsync(original, Ct)).ShouldBe(receipt);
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
        var stored = (await writer.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull();
        stored.Receipt.ShouldBe(receipt);
        stored.Manifest.Encode().ShouldBe(manifest.Encode());
        (await writer.GetManifestAsync(Guid.NewGuid(), Ct)).ShouldBeNull();
        EvidenceManifest other = new(Attempt, Activation, new string('b', 64), manifest.Members, manifest.AffectedKeys.Keys, []);
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendManifestAsync(other, Ct));

        // The refusal leaves the original in place: same receipt, same content, same bytes. It is read before the original
        // is appended again, since that append would write a deleted manifest back.
        await AssertManifestUntouchedAsync(writer, manifest, receipt);
        (await writer.AppendManifestAsync(manifest, Ct)).ShouldBe(receipt);
    }

    // Adoption requires identical members (their order and predecessors), affected keys and dependencies, and activation,
    // not just the same unit binding: with the binding kept, each of these is refused and the original reads back as it was.
    [Theory]
    [InlineData("members")]
    [InlineData("memberOrder")]
    [InlineData("memberPredecessor")]
    [InlineData("affectedKeys")]
    [InlineData("dependencies")]
    [InlineData("activation")]
    public async Task AManifestWithTheSameBindingButAnotherShape_IsRefused_AndTheOriginalSurvives(string change)
    {
        IEvidenceWriter writer = CreateWriter();
        (EvidenceManifest manifest, EvidenceManifest other) = await ShapedManifestsAsync(writer, change);
        other.UnitBinding.ShouldBe(manifest.UnitBinding);
        other.Encode().ShouldNotBe(manifest.Encode());
        ManifestReceipt receipt = await writer.AppendManifestAsync(manifest, Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendManifestAsync(other, Ct));

        await AssertManifestUntouchedAsync(writer, manifest, receipt);
        (await writer.AppendManifestAsync(manifest, Ct)).ShouldBe(receipt);
    }

    // A manifest and another with the same unit binding that differs in one part of its shape. The members they name are
    // appended to the writer first.
    private static async Task<(EvidenceManifest Manifest, EvidenceManifest Other)> ShapedManifestsAsync(IEvidenceWriter writer, string change)
    {
        Guid anotherActivation = Guid.Parse("1f2e3d4c-5b6a-4978-8695-a4b3c2d1e0f9");
        string binding = new('a', 64);
        EvidenceReceipt ledger = await writer.AppendAsync(Record(DateTimeOffset.UnixEpoch), Ct);
        EvidenceReceipt reserved = await writer.AppendAsync(PlacementRecord(DateTimeOffset.UnixEpoch), Ct);
        var ledgerMember = new ManifestMember(ledger, null);
        var reservedMember = new ManifestMember(reserved, null);
        PlacementLockKey[] keys = [LockKey];
        switch (change)
        {
            case "members":
                return (new(Attempt, Activation, binding, [ledgerMember], keys, []),
                    new(Attempt, Activation, binding, [ledgerMember, reservedMember], keys, []));
            case "memberOrder":
                return (new(Attempt, Activation, binding, [ledgerMember, reservedMember], keys, []),
                    new(Attempt, Activation, binding, [reservedMember, ledgerMember], keys, []));
            case "memberPredecessor":
                // A member that follows a predecessor from another attempt (an external one, so that attempt is a dependency);
                // the other names a different receipt on the same chain at the preceding sequence.
                EvidenceReceipt external = await writer.AppendAsync(PlacementRecord(DateTimeOffset.UnixEpoch, attempt: OtherAttempt), Ct);
                EvidenceReceipt committed = await writer.AppendAsync(PlacementRecord(DateTimeOffset.UnixEpoch, 2, external), Ct);
                EvidenceReceipt otherPredecessor = EvidenceReceipt.ForRecord(
                    OtherAttempt, EvidenceStream.Placement, Convert.FromHexString(EvidenceWriterFixtures.PlacementKey), 1, new string('f', 64));
                otherPredecessor.ShouldNotBe(external);
                ManifestReceipt[] dependencies = [new(OtherAttempt, new string('9', 64))];
                return (new(Attempt, Activation, binding, [new ManifestMember(committed, external)], keys, dependencies),
                    new(Attempt, Activation, binding, [new ManifestMember(committed, otherPredecessor)], keys, dependencies));
            case "affectedKeys":
                return (new(Attempt, Activation, binding, [ledgerMember], keys, []),
                    new(Attempt, Activation, binding, [ledgerMember], [.. keys, OtherLockKey], []));
            case "dependencies":
                return (new(Attempt, Activation, binding, [ledgerMember], keys, []),
                    new(Attempt, Activation, binding, [ledgerMember], keys, [new ManifestReceipt(OtherAttempt, new string('9', 64))]));
            case "activation":
                return (new(Attempt, Activation, binding, [ledgerMember], keys, []),
                    new(Attempt, anotherActivation, binding, [ledgerMember], keys, []));
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, null);
        }
    }

    // The manifest an attempt has reads back with the receipt it was appended under and the bytes it was appended with,
    // and those are the bytes stored at its path.
    private async Task AssertManifestUntouchedAsync(IEvidenceWriter writer, EvidenceManifest manifest, ManifestReceipt receipt)
    {
        var stored = (await writer.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull();
        stored.Receipt.ShouldBe(receipt);
        stored.Manifest.Encode().ShouldBe(manifest.Encode());
        (await ReadRawAsync(receipt.BlobName)).ShouldBe(manifest.Encode());
    }

    // Records a store holds at a path that is not theirs, with their own correct hash, are not that path's record: a read
    // refuses them, and an append of the record the path belongs to neither adopts nor replaces them, so each failure
    // leaves exactly those bytes at the path.
    [Theory]
    [InlineData("otherAttemptAtTheSamePosition")]
    [InlineData("otherSequenceOfTheSameChain")]
    [InlineData("nonGenesisOfAnotherAttempt")]
    [InlineData("placementMemberOfAnotherAttempt")]
    [InlineData("placementChainAtALedgerPath")]
    public async Task ARecordStoredAtAnotherRecordsPath_IsNeverReadAsThatRecord(string kind)
    {
        IEvidenceWriter writer = CreateWriter();
        (EvidenceRecord misplaced, EvidenceRecord owner) = MisplacedRecord(kind);
        byte[] bytes = misplaced.Encode();
        EvidenceReceipt ownerPath = PathOf(owner, bytes);
        ownerPath.ShouldNotBe(PathOf(misplaced, bytes), "the bytes are at a path that is not theirs");
        await OverwriteAsync(ownerPath.BlobName, bytes);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.ReadRecordAsync(ownerPath, Ct));
        (await ReadRawAsync(ownerPath.BlobName)).ShouldBe(bytes);
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendAsync(owner, Ct));
        (await ReadRawAsync(ownerPath.BlobName)).ShouldBe(bytes);
    }

    // A record that was never written is unavailable evidence: the read throws, it never returns null or a default.
    [Fact]
    public async Task ARecordThatWasNeverWritten_ThrowsOnRead()
    {
        IEvidenceWriter writer = CreateWriter();

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.ReadRecordAsync(ReceiptOf(Record(DateTimeOffset.UnixEpoch).Encode()), Ct));
    }

    // The same for a manifest: another attempt's manifest bytes at this attempt's path are not this attempt's manifest.
    [Fact]
    public async Task AManifestStoredAtAnotherAttemptsPath_IsNeverReadAsThatAttemptsManifest()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceManifest misplaced = await ManifestAsync(writer, Ct, OtherAttempt);
        EvidenceManifest owner = await ManifestAsync(writer, Ct);
        byte[] bytes = misplaced.Encode();
        string path = new ManifestReceipt(Attempt, HashOf(bytes)).BlobName;
        await OverwriteAsync(path, bytes);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.GetManifestAsync(Attempt, Ct));
        (await ReadRawAsync(path)).ShouldBe(bytes);
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendManifestAsync(owner, Ct));
        (await ReadRawAsync(path)).ShouldBe(bytes);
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
    // append never adopts or replaces them, so each failure leaves exactly those bytes at the path.
    [Fact]
    public async Task AManifestWhoseStoredBytesAreMalformed_Throws_AndIsNeverAbsence()
    {
        IEvidenceWriter writer = CreateWriter();
        EvidenceManifest manifest = await ManifestAsync(writer, Ct);
        ManifestReceipt receipt = await writer.AppendManifestAsync(manifest, Ct);
        byte[] malformed = Encoding.UTF8.GetBytes("not a manifest");
        await OverwriteAsync(receipt.BlobName, malformed);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.GetManifestAsync(Attempt, Ct));
        (await ReadRawAsync(receipt.BlobName)).ShouldBe(malformed);
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendManifestAsync(manifest, Ct));
        (await ReadRawAsync(receipt.BlobName)).ShouldBe(malformed);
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

    // A seal of a different manifest of the same attempt (another unit binding) is a well-formed seal, yet not this one. A
    // seal of one manifest and one committed range encodes to one set of bytes, so a different valid seal at the path is
    // for another manifest or another range. Here that other seal's bytes are already durable at the seal path, and the
    // append of the seal built from the manifest the caller read back and verified (the AppendSealAsync precondition) is
    // refused rather than adopting them; the refusal leaves exactly those bytes at the path. (The other order, the right
    // seal stored first, is ASealOfTheSameManifestWithAnotherFirstVersion.)
    [Fact]
    public async Task ADifferentValidSealAlreadyAtTheSealPath_IsRefused_AndItsBytesSurvive()
    {
        IEvidenceWriter writer = CreateWriter();
        (CommitSeal seal, _) = await SealedManifestAsync(writer);
        byte[] foreign = (await OtherSealAsync(writer, seal)).Encode();
        string path = new SealReceipt(seal, HashOf(seal.Encode())).BlobName;
        await OverwriteAsync(path, foreign);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendSealAsync(seal, Ct));

        (await ReadRawAsync(path)).ShouldBe(foreign);
    }

    // A catalog manifest's seal maps its placement members, in order, to consecutive versions from the first one it
    // commits; verification returns that range and mapping with the seal intact.
    [Fact]
    public async Task ACatalogSeal_VerifiesWithItsRangeAndMappingIntact()
    {
        IEvidenceWriter writer = CreateWriter();
        (CommitSeal seal, _) = await CatalogSealsAsync(writer);
        seal.Mutations.Count.ShouldBe(2);

        SealReceipt receipt = await writer.AppendSealAsync(seal, Ct);

        SealReceipt verified = (await writer.VerifySealAsync(Attempt, Ct)).ShouldNotBeNull();
        verified.ShouldBe(receipt);
        verified.Seal.Range.ShouldBe(new VersionRange(Activation, 10, 2));
        verified.Seal.Mutations.ShouldBe(seal.Mutations);
        verified.Seal.Mutations.Select(m => m.Sequence).ShouldBe([1L, 2L]);
        (await writer.AppendSealAsync(seal, Ct)).ShouldBe(receipt);
    }

    // The seal path is create-only: with the right seal stored, a seal of the same manifest that commits another first
    // version is refused, and the path still holds the original seal's bytes, which verify with the original range.
    [Fact]
    public async Task ASealOfTheSameManifestWithAnotherFirstVersion_IsRefused_AndTheOriginalSurvives()
    {
        IEvidenceWriter writer = CreateWriter();
        (CommitSeal seal, CommitSeal otherSeal) = await CatalogSealsAsync(writer);
        SealReceipt original = await writer.AppendSealAsync(seal, Ct);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendSealAsync(otherSeal, Ct));

        (await ReadRawAsync(original.BlobName)).ShouldBe(seal.Encode());
        SealReceipt verified = (await writer.VerifySealAsync(Attempt, Ct)).ShouldNotBeNull();
        verified.ShouldBe(original);
        verified.Seal.Range.ShouldBe(new VersionRange(Activation, 10, 2));
        (await writer.AppendSealAsync(seal, Ct)).ShouldBe(original);
    }

    // The other order: another legal first version is already durable (a lost response), so appending this one is
    // refused rather than adopting the stored seal, and the stored seal stays as it was.
    [Fact]
    public async Task ASealOfTheSameManifest_WhoseOtherFirstVersionIsAlreadyStored_IsRefused()
    {
        IEvidenceWriter writer = CreateWriter();
        (CommitSeal seal, CommitSeal otherSeal) = await CatalogSealsAsync(writer);
        byte[] otherBytes = otherSeal.Encode();
        string path = new SealReceipt(otherSeal, HashOf(otherBytes)).BlobName;
        await OverwriteAsync(path, otherBytes);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendSealAsync(seal, Ct));

        (await ReadRawAsync(path)).ShouldBe(otherBytes);
        SealReceipt verified = (await writer.VerifySealAsync(Attempt, Ct)).ShouldNotBeNull();
        verified.ContentHash.ShouldBe(HashOf(otherBytes));
        verified.Seal.Range.ShouldBe(new VersionRange(Activation, 20, 2));
    }

    // Bytes that are not a valid seal are unavailable evidence: verification throws rather than reporting absence, and an
    // append never adopts or replaces them, so each failure leaves exactly those bytes at the path.
    [Fact]
    public async Task ASealWhoseStoredBytesAreCorrupt_FailsClosed()
    {
        IEvidenceWriter writer = CreateWriter();
        (CommitSeal seal, _) = await SealedManifestAsync(writer);
        SealReceipt receipt = await writer.AppendSealAsync(seal, Ct);
        byte[] corrupt = Encoding.UTF8.GetBytes("not a seal");
        await OverwriteAsync(receipt.BlobName, corrupt);

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.VerifySealAsync(Attempt, Ct));
        (await ReadRawAsync(receipt.BlobName)).ShouldBe(corrupt);
        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.AppendSealAsync(seal, Ct));
        (await ReadRawAsync(receipt.BlobName)).ShouldBe(corrupt);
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
        string binding = (manifest.UnitBinding[0] == '0' ? "1" : "0") + manifest.UnitBinding[1..];
        CommitSeal seal;
        ManifestReceipt manifestReceipt;
        byte[]? manifestBytes;

        if (damage == "missing")
        {
            // The manifest is deliberately never appended: this is the seal-only store, not a caller that met the precondition.
            manifestReceipt = new ManifestReceipt(Attempt, HashOf(manifest.Encode()));
            seal = new CommitSeal(manifest, manifestReceipt, VersionRange.Empty(Activation));
            byte[] sealBytes = seal.Encode();
            await OverwriteAsync(new SealReceipt(seal, HashOf(sealBytes)).BlobName, sealBytes);
            manifestBytes = null;
        }
        else
        {
            var stored = await StoredManifestAsync(writer, manifest);
            manifestReceipt = stored.Receipt;
            seal = new CommitSeal(stored.Manifest, stored.Receipt, VersionRange.Empty(Activation));
            await writer.AppendSealAsync(seal, Ct);

            // The replacement manifest still verifies under its own bytes, so only the seal's recorded manifest hash refuses it.
            manifestBytes = new EvidenceManifest(Attempt, Activation, binding, manifest.Members, manifest.AffectedKeys.Keys, manifest.Dependencies).Encode();
            await OverwriteAsync(manifestReceipt.BlobName, manifestBytes);
            (await writer.GetManifestAsync(Attempt, Ct)).ShouldNotBeNull().Receipt.ShouldNotBe(manifestReceipt);
        }

        await Should.ThrowAsync<PlacementUnavailableException>(() => writer.VerifySealAsync(Attempt, Ct));

        // The failed verification leaves both paths as they were.
        (await ReadRawAsync(new SealReceipt(seal, HashOf(seal.Encode())).BlobName)).ShouldBe(seal.Encode());
        (await ReadRawAsync(manifestReceipt.BlobName)).ShouldBe(manifestBytes);
    }

    // A valid seal of another manifest of the same attempt (a different unit binding), used only as raw bytes put at the
    // seal path; it is never appended through the writer, since that manifest is never appended or read back.
    private static async Task<CommitSeal> OtherSealAsync(IEvidenceWriter writer, CommitSeal seal)
    {
        EvidenceManifest manifest = await ManifestAsync(writer, Ct);
        string binding = (manifest.UnitBinding[0] == '0' ? "1" : "0") + manifest.UnitBinding[1..];
        var other = new EvidenceManifest(Attempt, Activation, binding, manifest.Members, manifest.AffectedKeys.Keys, manifest.Dependencies);
        var otherSeal = new CommitSeal(other, new ManifestReceipt(Attempt, HashOf(other.Encode())), VersionRange.Empty(Activation));
        otherSeal.Encode().ShouldNotBe(seal.Encode());
        return otherSeal;
    }

    // A refused append leaves the original record as it was: it reads back under its receipt (the read verifies the stored
    // bytes against the receipt's hash, identity and facts) equal to the original, and its canonical bytes are the ones
    // stored at the path.
    private async Task AssertRecordUntouchedAsync(IEvidenceWriter writer, EvidenceRecord original, EvidenceReceipt receipt)
    {
        (await writer.ReadRecordAsync(receipt, Ct)).ShouldBe(original);
        (await ReadRawAsync(receipt.BlobName)).ShouldBe(original.Encode());
    }

    // The receipt the record would have at its own path, were its bytes these.
    private static EvidenceReceipt PathOf(EvidenceRecord record, byte[] bytes) =>
        EvidenceReceipt.ForRecord(record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, HashOf(bytes));

    // Evidence a store holds at a path whose receipt it does not belong to: its hash is right, its identity is not.
    private static (EvidenceRecord Misplaced, EvidenceRecord Owner) MisplacedRecord(string kind) => kind switch
    {
        "otherAttemptAtTheSamePosition" => (Record(DateTimeOffset.UnixEpoch, attempt: OtherAttempt), Record(DateTimeOffset.UnixEpoch)),
        "otherSequenceOfTheSameChain" => (LedgerSuccessor(DateTimeOffset.UnixEpoch), Record(DateTimeOffset.UnixEpoch)),
        "nonGenesisOfAnotherAttempt" => (LedgerSuccessor(DateTimeOffset.UnixEpoch, attempt: OtherAttempt), LedgerSuccessor(DateTimeOffset.UnixEpoch)),
        "placementMemberOfAnotherAttempt" => (PlacementRecord(DateTimeOffset.UnixEpoch, attempt: OtherAttempt), PlacementRecord(DateTimeOffset.UnixEpoch)),
        "placementChainAtALedgerPath" => (PlacementRecord(DateTimeOffset.UnixEpoch), Record(DateTimeOffset.UnixEpoch)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    // The manifest an attempt has once its member is durable, read back as the seal precondition requires: the
    // read-back receipt is the append's and the read-back manifest encodes to the appended bytes.
    private static async Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)> StoredManifestAsync(IEvidenceWriter writer, EvidenceManifest manifest)
    {
        ManifestReceipt appended = await writer.AppendManifestAsync(manifest, Ct);
        var stored = (await writer.GetManifestAsync(manifest.AttemptId, Ct)).ShouldNotBeNull();
        stored.Receipt.ShouldBe(appended);
        stored.Manifest.Encode().ShouldBe(manifest.Encode());
        return stored;
    }

    private static async Task<(CommitSeal Seal, ManifestReceipt ManifestReceipt)> SealedManifestAsync(IEvidenceWriter writer)
    {
        var stored = await StoredManifestAsync(writer, await ManifestAsync(writer, Ct));
        return (new CommitSeal(stored.Manifest, stored.Receipt, VersionRange.Empty(Activation)), stored.Receipt);
    }

    // A catalog manifest, stored and read back, and two seals of it that differ only in the first version they commit.
    private static async Task<(CommitSeal Seal, CommitSeal OtherSeal)> CatalogSealsAsync(IEvidenceWriter writer)
    {
        var stored = await StoredManifestAsync(writer, await CatalogManifestAsync(writer, Ct));
        var seal = new CommitSeal(stored.Manifest, stored.Receipt, new VersionRange(Activation, 10, 2));
        var otherSeal = new CommitSeal(stored.Manifest, stored.Receipt, new VersionRange(Activation, 20, 2));
        otherSeal.Encode().ShouldNotBe(seal.Encode());
        return (seal, otherSeal);
    }

    // The receipt a record of these bytes would have at the fixture record's path.
    private static EvidenceReceipt ReceiptOf(byte[] bytes) =>
        EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Ledger, Convert.FromHexString(RecordKey), 1, HashOf(bytes));

    private static string HashOf(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
