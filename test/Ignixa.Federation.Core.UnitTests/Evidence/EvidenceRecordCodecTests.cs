using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>
/// The record's canonical bytes (<see cref="EvidenceRecord.Encode"/>), its strict decoder and adoption by decoded fields.
/// </summary>
/// <remarks>
/// The known-answer vectors are evidence format version 1, a stable candidate (see <see cref="EvidenceFormat"/>): until
/// the final freeze they change only by an explicit design ruling with updated vectors and an impact assessment, and they
/// are immutable after it. No record vector carries a protected payload: the envelope's canonical bytes are pinned by
/// <see cref="ProtectedPayloadTests"/>, and the ClaimFacts plaintext inside it is Part 2's. A ClaimFacts record is
/// covered by round-trip, strict-decode and adoption tests only.
/// </remarks>
public sealed class EvidenceRecordCodecTests
{
    // KAT (changes only by an explicit v1 ruling): a placement record at sequence 2, with a fact value an encoder would escape.
    private const string PlacementKat =
        """{"formatVersion":1,"attemptId":"5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d","stream":"placement","recordKey":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","sequence":2,"transition":"Committed","target":{"alias":"k7q2","generation":3,"placementEpoch":7},"activationId":"0e7d2c1b-6a59-4f48-8e37-2d1c0b9a8f76","prevHash":"abababababababababababababababababababababababababababababababab","utc":"2026-03-04T05:06:07.1234567Z","facts":{"note":"a+b<c>&'`~ z","unitBinding":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}""";

    private const string PlacementKatHash = "3a7b9f9408a3e368904ed96eac24ea71c412234e5ca145e0236bdbfccb0534ed";

    // KAT (changes only by an explicit v1 ruling): a ledger genesis record with no facts.
    private const string LedgerKat =
        """{"formatVersion":1,"attemptId":"5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d","stream":"ledger","recordKey":"3333333333333333333333333333333333333333333333333333333333333333","sequence":1,"transition":"Claimed","target":{"alias":"k7q2","generation":3,"placementEpoch":7},"activationId":"0e7d2c1b-6a59-4f48-8e37-2d1c0b9a8f76","prevHash":"0000000000000000000000000000000000000000000000000000000000000000","utc":"1970-01-01T00:00:00.0000000Z","facts":{}}""";

    private const string LedgerKatHash = "942001af99c89680f2badc427f37eb5cf8b2c2eaa564cb12ea59771e00c19104";

    private static readonly Guid Attempt = Guid.Parse("5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d");
    private static readonly Guid Activation = Guid.Parse("0e7d2c1b-6a59-4f48-8e37-2d1c0b9a8f76");
    private static readonly string PlacementKey = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));
    private static readonly string LedgerKey = new('3', 64);
    private static readonly Target KatTarget = new(ShardAlias.Parse("k7q2"), 3, 7);

    [Fact]
    public void Encode_WritesTheKnownAnswer_ForAPlacementRecord()
    {
        byte[] bytes = PlacementRecord().Encode();

        Encoding.UTF8.GetString(bytes).ShouldBe(PlacementKat);
        Hash(bytes).ShouldBe(PlacementKatHash);
    }

    [Fact]
    public void Encode_WritesTheKnownAnswer_ForALedgerGenesisRecord()
    {
        byte[] bytes = LedgerRecord().Encode();

        Encoding.UTF8.GetString(bytes).ShouldBe(LedgerKat);
        Hash(bytes).ShouldBe(LedgerKatHash);
    }

    [Fact]
    public void Decode_ReadsTheKnownAnswers_BackIntoTheirRecords()
    {
        EvidenceRecord.Decode(Encoding.UTF8.GetBytes(PlacementKat), PlacementReceipt(PlacementKatHash)).ShouldBe(PlacementRecord());
        EvidenceRecord.Decode(Encoding.UTF8.GetBytes(LedgerKat), LedgerReceipt(LedgerKatHash)).ShouldBe(LedgerRecord());
    }

    [Fact]
    public void Decode_KeepsUtcTicksAndFactsExactly()
    {
        DateTimeOffset utc = new(new DateTime(638_765_432_109_876_543, DateTimeKind.Utc));
        EvidenceRecord record = PlacementRecord(utc: utc);
        byte[] bytes = record.Encode();

        EvidenceRecord decoded = EvidenceRecord.Decode(bytes, PlacementReceipt(Hash(bytes)));

        decoded.Utc.UtcTicks.ShouldBe(utc.UtcTicks);
        decoded.Facts.ShouldBe(record.Facts, ignoreOrder: true);
        decoded.Encode().ShouldBe(bytes);
    }

    [Theory]
    [MemberData(nameof(NonCanonicalPlacementRecords))]
    public void Decode_RefusesANonCanonicalOrInvalidRecord_EvenUnderItsOwnHash(string reason, byte[] bytes)
    {
        // The receipt carries the document's own hash at the canonical path, so only the content check can refuse it.
        ShouldBeMalformed(() => EvidenceRecord.Decode(bytes, PlacementReceipt(Hash(bytes))), reason);
    }

    public static StoredDocumentTheoryData NonCanonicalPlacementRecords() => new()
    {
        { "a raw 0xFF byte in a fact value", StoredDocumentTheoryData.WithRawByte(PlacementKat, "a+b", 0xFF) },
        { "a raw 0xFF byte in a fact key", StoredDocumentTheoryData.WithRawByte(PlacementKat, "\"no", 0xFF) },
        { "a raw DEL byte in a fact value", StoredDocumentTheoryData.WithRawByte(PlacementKat, "a+b", 0x7F) },
        { "whitespace between tokens", PlacementKat.Replace("{\"formatVersion\"", "{ \"formatVersion\"", StringComparison.Ordinal) },
        { "a trailing newline", PlacementKat + "\n" },
        { "a comment", PlacementKat.Replace("{\"formatVersion\"", "{/*c*/\"formatVersion\"", StringComparison.Ordinal) },
        { "a byte order mark", "\uFEFF" + PlacementKat },
        { "an unknown member", PlacementKat.Replace("\"attemptId\"", "\"extra\":1,\"attemptId\"", StringComparison.Ordinal) },
        { "an unknown trailing member", PlacementKat[..^1] + ",\"extra\":1}" },
        { "a duplicate member", PlacementKat.Replace("\"sequence\":2,", "\"sequence\":2,\"sequence\":2,", StringComparison.Ordinal) },
        { "reordered members", Swap(PlacementKat, "\"attemptId\":\"5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d\"", "\"stream\":\"placement\"") },
        { "a missing member", PlacementKat.Replace("\"transition\":\"Committed\",", string.Empty, StringComparison.Ordinal) },
        { "an escaped string", PlacementKat.Replace("\"Committed\"", "\"Committ\\u0065d\"", StringComparison.Ordinal) },
        { "an escaped name", PlacementKat.Replace("\"sequence\"", "\"\\u0073equence\"", StringComparison.Ordinal) },
        { "an escaped fact key", PlacementKat.Replace("\"note\"", "\"n\\u006fte\"", StringComparison.Ordinal) },
        { "a null value", PlacementKat.Replace("\"transition\":\"Committed\"", "\"transition\":null", StringComparison.Ordinal) },
        { "null facts", PlacementKat[..PlacementKat.IndexOf("{\"note\"", StringComparison.Ordinal)] + "null}" },
        { "a fractional integer", PlacementKat.Replace("\"sequence\":2,", "\"sequence\":2.0,", StringComparison.Ordinal) },
        { "an exponent integer", PlacementKat.Replace("\"sequence\":2,", "\"sequence\":2e0,", StringComparison.Ordinal) },
        { "a leading-zero integer", PlacementKat.Replace("\"generation\":3,", "\"generation\":03,", StringComparison.Ordinal) },
        { "a negative integer", PlacementKat.Replace("\"generation\":3,", "\"generation\":-3,", StringComparison.Ordinal) },
        { "a quoted integer", PlacementKat.Replace("\"sequence\":2,", "\"sequence\":\"2\",", StringComparison.Ordinal) },
        { "an integer beyond long", PlacementKat.Replace("\"sequence\":2,", "\"sequence\":9223372036854775808,", StringComparison.Ordinal) },
        { "a utc with fewer fraction digits", PlacementKat.Replace(".1234567Z", ".123456Z", StringComparison.Ordinal) },
        { "a utc with an offset", PlacementKat.Replace(".1234567Z", ".1234567+00:00", StringComparison.Ordinal) },
        { "a utc with a lowercase z", PlacementKat.Replace(".1234567Z", ".1234567z", StringComparison.Ordinal) },
        { "an uppercase guid", PlacementKat.Replace("5a4b3c2d-1e0f-4a9b", "5A4B3C2D-1E0F-4A9B", StringComparison.Ordinal) },
        { "a braced guid", PlacementKat.Replace("\"0e7d2c1b-6a59-4f48-8e37-2d1c0b9a8f76\"", "\"{0e7d2c1b-6a59-4f48-8e37-2d1c0b9a8f76}\"", StringComparison.Ordinal) },
        { "an uppercase hash", PlacementKat.Replace("\"prevHash\":\"ab", "\"prevHash\":\"AB", StringComparison.Ordinal) },
        { "an unknown stream", PlacementKat.Replace("\"placement\"", "\"Placement\"", StringComparison.Ordinal) },
        { "an unknown transition", PlacementKat.Replace("\"Committed\"", "\"committed\"", StringComparison.Ordinal) },
        { "a zero predecessor after genesis", PlacementKat.Replace(string.Concat(Enumerable.Repeat("ab", 32)), new string('0', 64), StringComparison.Ordinal) },
        { "trailing bytes", PlacementKat + "{}" },
        { "a trailing comma", PlacementKat[..^1] + ",}" },
        { "a format version from the future", PlacementKat.Replace("\"formatVersion\":1", "\"formatVersion\":2", StringComparison.Ordinal) },
        { "format version zero", PlacementKat.Replace("\"formatVersion\":1", "\"formatVersion\":0", StringComparison.Ordinal) },
        { "a format version beyond int", PlacementKat.Replace("\"formatVersion\":1", "\"formatVersion\":4294967297", StringComparison.Ordinal) },
        { "facts out of ordinal order", Swap(PlacementKat, "\"note\":\"a+b<c>&'`~ z\"", "\"unitBinding\":\"" + new string('a', 64) + "\"") },
        { "a duplicate fact key", PlacementKat.Replace("{\"note\":", "{\"note\":\"x\",\"note\":", StringComparison.Ordinal) },
        { "a non-string fact value", PlacementKat.Replace("\"note\":\"a+b<c>&'`~ z\"", "\"note\":1", StringComparison.Ordinal) },
        { "a fact outside the character set", PlacementKat.Replace("a+b<c>", "a+b\u00e9c>", StringComparison.Ordinal) },
        { "a fact with a raw control character", PlacementKat.Replace("a+b<c>", "a+b\tc>", StringComparison.Ordinal) },
        { "a payload on a record that is not ClaimFacts", PlacementKat[..^1] + ",\"protectedPayload\":[{\"scope\":\"service\",\"keyId\":\"service\",\"keyVersion\":1,\"ciphertext\":\"AQID\"}]}" },
        { "a record key that is not the path's", PlacementKat.Replace("0123456789abcdef0123", "f123456789abcdef0123", StringComparison.Ordinal) },
        { "an attempt that is not the path's", PlacementKat.Replace("5a4b3c2d-1e0f", "6a4b3c2d-1e0f", StringComparison.Ordinal) },
        { "a sequence that is not the path's", PlacementKat.Replace("\"sequence\":2,", "\"sequence\":3,", StringComparison.Ordinal) },
        { "an array root", "[" + PlacementKat + "]" },
        { "an empty document", string.Empty },
    };

    [Fact]
    public void Decode_RefusesBytesWhoseHashIsNotTheReceipts()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(PlacementKat);

        ShouldBeMalformed(() => EvidenceRecord.Decode(bytes, PlacementReceipt(new string('0', 64))), "hash mismatch");
    }

    [Fact]
    public void Decode_RefusesValidBytesUnderAnotherRecordsPath()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(PlacementKat);
        string hash = Hash(bytes);
        EvidenceReceipt[] wrongPaths =
        [
            EvidenceReceipt.ForRecord(Guid.NewGuid(), EvidenceStream.Placement, Convert.FromHexString(PlacementKey), 2, hash),
            EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Ledger, Convert.FromHexString(PlacementKey), 2, hash),
            EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Placement, Convert.FromHexString(LedgerKey), 2, hash),
            EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Placement, Convert.FromHexString(PlacementKey), 1, hash),
        ];

        foreach (EvidenceReceipt receipt in wrongPaths)
        {
            ShouldBeMalformed(() => EvidenceRecord.Decode(bytes, receipt), receipt.BlobName);
        }
    }

    [Fact]
    public void Decode_RefusesADocumentOverTheCap()
    {
        byte[] bytes = new byte[EvidenceRecord.MaxRecordBytes + 1];
        Encoding.UTF8.GetBytes(PlacementKat).CopyTo(bytes, 0);
        bytes.AsSpan(PlacementKat.Length).Fill((byte)' ');

        ShouldBeMalformed(() => EvidenceRecord.Decode(bytes, PlacementReceipt(Hash(bytes))), "over the cap");
    }

    [Fact]
    public void Decode_ANullReceipt_IsAnArgumentError() =>
        Should.Throw<ArgumentNullException>(() => EvidenceRecord.Decode(Encoding.UTF8.GetBytes(PlacementKat), null!));

    [Fact]
    public void Decode_RefusesAReservedRecordAtSequenceTwo_UnderItsOwnHashAndPath()
    {
        // The sequence rule (#169) is the draft's, and every decode rebuilds the draft, so a stored image the rule forbids
        // never reads: here a well-formed, canonical Reserved record at sequence 2, at its own path and hash.
        byte[] bytes = PlacementImage(EvidenceTransitions.Reserved, 2);

        ShouldBeMalformed(() => EvidenceRecord.Decode(bytes, PlacementReceiptAt(2, Hash(bytes))), "Reserved at sequence 2");
    }

    [Theory]
    [InlineData(EvidenceTransitions.Reserved, 3)]
    [InlineData(EvidenceTransitions.Registered, 2)]
    [InlineData(EvidenceTransitions.Committed, 1)]
    [InlineData(EvidenceTransitions.Retired, 1)]
    [InlineData(EvidenceTransitions.Quarantined, 1)]
    [InlineData(EvidenceTransitions.QuarantineCleared, 1)]
    public void Decode_RefusesAPlacementTransitionAtASequenceTheRuleForbids(string transition, long sequence)
    {
        byte[] bytes = PlacementImage(transition, sequence);

        ShouldBeMalformed(() => EvidenceRecord.Decode(bytes, PlacementReceiptAt(sequence, Hash(bytes))), $"{transition} at {sequence}");
    }

    [Theory]
    [InlineData(EvidenceTransitions.Assigned, 1)]
    [InlineData(EvidenceTransitions.Assigned, 2)]
    [InlineData(EvidenceTransitions.Assigned, 5)]
    [InlineData(EvidenceTransitions.Reserved, 1)]
    [InlineData(EvidenceTransitions.Registered, 1)]
    [InlineData(EvidenceTransitions.Committed, 2)]
    [InlineData(EvidenceTransitions.Retired, 3)]
    [InlineData(EvidenceTransitions.Quarantined, 3)]
    [InlineData(EvidenceTransitions.QuarantineCleared, 4)]
    public void Decode_ReadsAPlacementTransitionAtASequenceTheRuleAllows(string transition, long sequence)
    {
        // The positive control of the refusals above, Assigned after genesis included: it still decodes (#169).
        byte[] bytes = PlacementImage(transition, sequence);

        EvidenceRecord decoded = EvidenceRecord.Decode(bytes, PlacementReceiptAt(sequence, Hash(bytes)));

        decoded.Transition.ShouldBe(transition);
        decoded.Sequence.ShouldBe(sequence);
    }

    // The placement KAT's bytes with another transition at another sequence, with a zero predecessor exactly at genesis.
    private static byte[] PlacementImage(string transition, long sequence) => Encoding.UTF8.GetBytes(PlacementKat
        .Replace("\"sequence\":2,", $"\"sequence\":{sequence},", StringComparison.Ordinal)
        .Replace("\"transition\":\"Committed\"", $"\"transition\":\"{transition}\"", StringComparison.Ordinal)
        .Replace(string.Concat(Enumerable.Repeat("ab", 32)), sequence == 1 ? new string('0', 64) : string.Concat(Enumerable.Repeat("ab", 32)), StringComparison.Ordinal));

    private static EvidenceReceipt PlacementReceiptAt(long sequence, string hash) =>
        EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Placement, Convert.FromHexString(PlacementKey), sequence, hash);

    // A ledger Administered is a census claim's terminal, directly after its Claimed, so it is sequence 2 only (#169,
    // Addendum 12). The ledger KAT's bytes with that transition at another sequence, under its own hash and path.
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void Decode_ReadsAnAdministeredLedgerRecordAtSequenceTwoOnly(long sequence, bool decodes)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(LedgerKat
            .Replace("\"sequence\":1,", $"\"sequence\":{sequence},", StringComparison.Ordinal)
            .Replace("\"transition\":\"Claimed\"", "\"transition\":\"Administered\"", StringComparison.Ordinal)
            .Replace(new string('0', 64), sequence == 1 ? new string('0', 64) : new string('a', 64), StringComparison.Ordinal));
        EvidenceReceipt receipt = EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Ledger, Convert.FromHexString(LedgerKey), sequence, Hash(bytes));

        if (decodes)
        {
            EvidenceRecord decoded = EvidenceRecord.Decode(bytes, receipt);

            decoded.Transition.ShouldBe(EvidenceTransitions.Administered);
            decoded.Sequence.ShouldBe(2);
            decoded.Encode().ShouldBe(bytes);
        }
        else
        {
            ShouldBeMalformed(() => EvidenceRecord.Decode(bytes, receipt), $"Administered at {sequence}");
        }
    }

    [Fact]
    public void TheLargestLegalRecord_FitsTheCap_AndRoundTrips()
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < 64; i++)
        {
            facts[i.ToString("D64", System.Globalization.CultureInfo.InvariantCulture)] = new string('~', 2048);
        }

        ProtectedPayload payload = ProtectedPayload.Seal(
            new FixedCiphertext(new byte[ProtectedPayload.MaxCiphertextBytes]), 1, new byte[ProtectedPayload.MaxPlaintextBytes], []);
        EvidenceRecord record = ClaimFactsRecord(DateTimeOffset.MaxValue, payload, facts);

        byte[] bytes = record.Encode();

        bytes.Length.ShouldBeLessThanOrEqualTo(EvidenceRecord.MaxRecordBytes);
        bytes.Length.ShouldBeGreaterThan(1_500_000, "the facts and ciphertext are at their bounds");
        EvidenceRecord.Decode(bytes, LedgerReceipt(Hash(bytes))).ShouldBe(record);
    }

    // A ClaimFacts record with its payload: round-trip, strict decode and adoption. Its bytes are not pinned.
    [Fact]
    public void AClaimFactsRecord_RoundTripsWithItsPayload_WrittenAsTheExistingPayloadCodecWritesIt()
    {
        EvidenceRecord record = ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3));

        byte[] bytes = record.Encode();

        string text = Encoding.UTF8.GetString(bytes);
        text.ShouldEndWith(",\"facts\":{},\"protectedPayload\":" + Encoding.UTF8.GetString(record.Payload!.CanonicalBytes()) + "}");
        EvidenceRecord decoded = EvidenceRecord.Decode(bytes, LedgerReceipt(Hash(bytes)));
        decoded.ShouldBe(record);
        decoded.Payload.ShouldBe(record.Payload);
    }

    // Record-level placement of the payload only; the payload's own text belongs to ProtectedPayload's codec, whose shape
    // may change before version 1 freezes, so these cases take it from CanonicalBytes rather than spelling it out.
    [Theory]
    [InlineData("a null payload")]
    [InlineData("a missing payload")]
    [InlineData("a payload before the facts")]
    public void Decode_RefusesAMisplacedClaimFactsPayload(string reason)
    {
        EvidenceRecord record = ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3));
        string payload = Encoding.UTF8.GetString(record.Payload!.CanonicalBytes());
        string member = ",\"protectedPayload\":" + payload;
        (string find, string replace) = reason switch
        {
            "a null payload" => (member, ",\"protectedPayload\":null"),
            "a missing payload" => (member, string.Empty),
            "a payload before the facts" => (",\"facts\":{}" + member, member + ",\"facts\":{}"),
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
        string text = Encoding.UTF8.GetString(record.Encode());
        text.ShouldContain(find);
        byte[] bytes = Encoding.UTF8.GetBytes(text.Replace(find, replace, StringComparison.Ordinal));

        ShouldBeMalformed(() => EvidenceRecord.Decode(bytes, LedgerReceipt(Hash(bytes))), reason);
    }

    // Addendum 11, T1: a reserved subject segment, or a second segment, fails the record closed; it is never skipped.
    [Theory]
    [InlineData("a subject segment")]
    [InlineData("a second segment")]
    public void Decode_RefusesAClaimFactsPayloadWithAnUnsupportedSegment(string reason)
    {
        EvidenceRecord record = ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3));
        string payload = Encoding.UTF8.GetString(record.Payload!.CanonicalBytes());
        const string Subject = "{\"scope\":\"subject\",\"keyId\":\"k1\",\"keyVersion\":1,\"ciphertext\":\"AQID\"}";
        string replacement = reason == "a subject segment" ? "[" + Subject + "]" : payload[..^1] + "," + Subject + "]";
        string text = Encoding.UTF8.GetString(record.Encode());
        text.ShouldContain(payload);
        byte[] bytes = Encoding.UTF8.GetBytes(text.Replace(payload, replacement, StringComparison.Ordinal));

        ShouldBeMalformed(() => EvidenceRecord.Decode(bytes, LedgerReceipt(Hash(bytes))), reason);
    }

    [Fact]
    public void CanAdopt_TheSameDecisionAtAnotherTime()
    {
        EvidenceRecord stored = PlacementRecord();

        EvidenceRecord.CanAdopt(stored, PlacementRecord(utc: DateTimeOffset.UnixEpoch)).ShouldBeTrue();
        EvidenceRecord.CanAdopt(stored, Decoded(stored)).ShouldBeTrue("a decoded record is the same decision");
    }

    [Theory]
    [InlineData("attempt")]
    [InlineData("prevHash")]
    [InlineData("recordKey")]
    [InlineData("sequence")]
    [InlineData("transition")]
    [InlineData("alias")]
    [InlineData("generation")]
    [InlineData("placementEpoch")]
    [InlineData("activation")]
    [InlineData("factValue")]
    [InlineData("factKey")]
    [InlineData("extraFact")]
    [InlineData("missingFact")]
    public void CanAdopt_RefusesAnyOtherDifference(string field)
    {
        EvidenceRecord stored = PlacementRecord();
        var facts = new Dictionary<string, string>(stored.Facts, StringComparer.Ordinal);
        EvidenceRecord candidate = field switch
        {
            "attempt" => PlacementRecord(attempt: Guid.NewGuid()),
            "prevHash" => PlacementRecord(prevHash: new string('c', 64)),
            "recordKey" => PlacementRecord(recordKey: new string('d', 64)),
            "sequence" => PlacementRecord(sequence: 3),
            "transition" => PlacementRecord(transition: EvidenceTransitions.Retired),
            "alias" => PlacementRecord(target: new Target(ShardAlias.Parse("k7q3"), 3, 7)),
            "generation" => PlacementRecord(target: new Target(KatTarget.ShardAlias, 4, 7)),
            "placementEpoch" => PlacementRecord(target: new Target(KatTarget.ShardAlias, 3, 8)),
            "activation" => PlacementRecord(activation: Guid.NewGuid()),
            "factValue" => PlacementRecord(facts: With(facts, "note", "a+b<c>&'`~ y")),
            "factKey" => PlacementRecord(facts: new Dictionary<string, string> { ["Note"] = facts["note"], ["unitBinding"] = facts["unitBinding"] }),
            "extraFact" => PlacementRecord(facts: With(facts, "extra", string.Empty)),
            "missingFact" => PlacementRecord(facts: new Dictionary<string, string> { ["unitBinding"] = facts["unitBinding"] }),
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        EvidenceRecord.CanAdopt(stored, candidate).ShouldBeFalse(field);
        EvidenceRecord.CanAdopt(candidate, stored).ShouldBeFalse(field);
    }

    [Fact]
    public void CanAdopt_AClaimFactsRecord_OnlyWithTheByteIdenticalPayload()
    {
        EvidenceRecord stored = Decoded(ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3), CommonLedgerFacts()));

        EvidenceRecord.CanAdopt(stored, ClaimFactsRecord(DateTimeOffset.UnixEpoch.AddMinutes(5), Payload(1, 2, 3), CommonLedgerFacts())).ShouldBeTrue();
        EvidenceRecord.CanAdopt(stored, ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 4), CommonLedgerFacts())).ShouldBeFalse("another ciphertext");
        EvidenceRecord.CanAdopt(stored, ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(2, [1, 2, 3]), CommonLedgerFacts())).ShouldBeFalse("another key version");
    }

    [Fact]
    public void CanAdopt_ALedgerRecordWithEveryCommonFact()
    {
        EvidenceRecord stored = Decoded(LedgerRecord(CommonLedgerFacts()));

        EvidenceRecord.CanAdopt(stored, LedgerRecord(CommonLedgerFacts())).ShouldBeTrue();
    }

    // IEvidenceWriter: for the ledger stream the fingerprint, caller scope, grant digest and interaction kind must be
    // identical, and a missing one never adopts, even when the other record lacks it the same way.
    [Theory]
    [InlineData(ClaimedFactNames.Fingerprint, false)]
    [InlineData(ClaimedFactNames.Fingerprint, true)]
    [InlineData(ClaimedFactNames.CallerScopeHash, false)]
    [InlineData(ClaimedFactNames.CallerScopeHash, true)]
    [InlineData(ClaimedFactNames.GrantDigest, false)]
    [InlineData(ClaimedFactNames.GrantDigest, true)]
    [InlineData(ClaimedFactNames.InteractionKind, false)]
    [InlineData(ClaimedFactNames.InteractionKind, true)]
    public void CanAdopt_ALedgerRecordLackingACommonFact_NeverAdopts(string fact, bool empty)
    {
        Dictionary<string, string> lacking = CommonLedgerFacts();
        if (empty)
        {
            lacking[fact] = string.Empty;
        }
        else
        {
            lacking.Remove(fact);
        }

        EvidenceRecord complete = LedgerRecord(CommonLedgerFacts());
        EvidenceRecord stored = Decoded(LedgerRecord(lacking));

        EvidenceRecord.CanAdopt(stored, LedgerRecord(lacking)).ShouldBeFalse("both lack it identically");
        EvidenceRecord.CanAdopt(stored, complete).ShouldBeFalse("the stored record lacks it");
        EvidenceRecord.CanAdopt(complete, LedgerRecord(lacking)).ShouldBeFalse("the candidate lacks it");

        EvidenceRecord claimFacts = Decoded(ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3), lacking));
        EvidenceRecord.CanAdopt(claimFacts, ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3), lacking))
            .ShouldBeFalse("a ClaimFacts record is a ledger record too");
    }

    [Fact]
    public void CanAdopt_APlacementRecord_NeedsNoCommonLedgerFact()
    {
        EvidenceRecord stored = PlacementRecord();

        stored.Facts.Keys.ShouldNotContain(ClaimedFactNames.Fingerprint);
        EvidenceRecord.CanAdopt(stored, PlacementRecord()).ShouldBeTrue();
    }

    // write-placement.md: unitBinding on every record, in both streams, must be nonempty, so a record without it never
    // adopts, even when the other record lacks it the same way.
    [Theory]
    [InlineData(EvidenceStream.Placement, false)]
    [InlineData(EvidenceStream.Placement, true)]
    [InlineData(EvidenceStream.Ledger, false)]
    [InlineData(EvidenceStream.Ledger, true)]
    public void CanAdopt_ARecordWithoutAUnitBinding_NeverAdopts(EvidenceStream stream, bool empty)
    {
        Dictionary<string, string> complete = stream == EvidenceStream.Ledger
            ? CommonLedgerFacts()
            : new(StringComparer.Ordinal) { [EvidenceRecord.UnitBindingFact] = new string('a', 64), ["note"] = "n" };
        var lacking = new Dictionary<string, string>(complete, StringComparer.Ordinal);
        if (empty)
        {
            lacking[EvidenceRecord.UnitBindingFact] = string.Empty;
        }
        else
        {
            lacking.Remove(EvidenceRecord.UnitBindingFact);
        }

        EvidenceRecord Record(Dictionary<string, string> facts) =>
            stream == EvidenceStream.Ledger ? LedgerRecord(facts) : PlacementRecord(facts: facts);

        EvidenceRecord.CanAdopt(Decoded(Record(complete)), Record(complete)).ShouldBeTrue("the control adopts");
        EvidenceRecord.CanAdopt(Decoded(Record(lacking)), Record(lacking)).ShouldBeFalse("both lack it identically");
        EvidenceRecord.CanAdopt(Decoded(Record(lacking)), Record(complete)).ShouldBeFalse("the stored record lacks it");
        EvidenceRecord.CanAdopt(Decoded(Record(complete)), Record(lacking)).ShouldBeFalse("the candidate lacks it");
        if (stream == EvidenceStream.Ledger)
        {
            EvidenceRecord.CanAdopt(
                    Decoded(ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3), lacking)),
                    ClaimFactsRecord(DateTimeOffset.UnixEpoch, Payload(1, 2, 3), lacking))
                .ShouldBeFalse("a ClaimFacts record needs one too");
        }
    }

    [Fact]
    public void CanAdopt_NullRecords_AreArgumentErrors()
    {
        Should.Throw<ArgumentNullException>(() => EvidenceRecord.CanAdopt(null!, PlacementRecord()));
        Should.Throw<ArgumentNullException>(() => EvidenceRecord.CanAdopt(PlacementRecord(), null!));
    }

    internal static void ShouldBeMalformed(Action decode, string reason)
    {
        InvalidDataException failure = Should.Throw<InvalidDataException>(decode, reason);
        failure.Message.ShouldBe(CanonicalJson.MalformedMessage, reason);
        failure.InnerException.ShouldBeNull(reason);
    }

    internal static string Swap(string text, string first, string second)
    {
        string pair = first + "," + second;
        text.ShouldContain(pair);
        return text.Replace(pair, second + "," + first, StringComparison.Ordinal);
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static EvidenceRecord Decoded(EvidenceRecord record)
    {
        byte[] bytes = record.Encode();
        return EvidenceRecord.Decode(
            bytes,
            EvidenceReceipt.ForRecord(record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, Hash(bytes)));
    }

    private static Dictionary<string, string> With(Dictionary<string, string> facts, string key, string value) =>
        new(facts, StringComparer.Ordinal) { [key] = value };

    private static EvidenceReceipt PlacementReceipt(string hash) =>
        EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Placement, Convert.FromHexString(PlacementKey), 2, hash);

    private static EvidenceReceipt LedgerReceipt(string hash) =>
        EvidenceReceipt.ForRecord(Attempt, EvidenceStream.Ledger, Convert.FromHexString(LedgerKey), 1, hash);

    private static EvidenceRecord PlacementRecord(
        DateTimeOffset? utc = null,
        Guid? attempt = null,
        string? prevHash = null,
        string? recordKey = null,
        long sequence = 2,
        string transition = EvidenceTransitions.Committed,
        Target? target = null,
        Guid? activation = null,
        Dictionary<string, string>? facts = null) =>
        new(
            new EvidenceDraft(
                EvidenceStream.Placement,
                recordKey ?? PlacementKey,
                transition,
                target ?? KatTarget,
                activation ?? Activation,
                sequence,
                utc ?? new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero).AddTicks(1_234_567),
                facts ?? new Dictionary<string, string> { ["unitBinding"] = new string('a', 64), ["note"] = "a+b<c>&'`~ z" }),
            attempt ?? Attempt,
            prevHash ?? string.Concat(Enumerable.Repeat("ab", 32)));

    private static EvidenceRecord LedgerRecord(Dictionary<string, string>? facts = null) =>
        new EvidenceDraft(
            EvidenceStream.Ledger, LedgerKey, EvidenceTransitions.Claimed, KatTarget, Activation, 1, DateTimeOffset.UnixEpoch,
            facts ?? new Dictionary<string, string>()).Bind(Attempt, predecessor: null);

    private static Dictionary<string, string> CommonLedgerFacts() => new(StringComparer.Ordinal)
    {
        [EvidenceRecord.UnitBindingFact] = new string('a', 64),
        [ClaimedFactNames.Fingerprint] = new string('f', 64),
        [ClaimedFactNames.CallerScopeHash] = new string('c', 64),
        [ClaimedFactNames.GrantDigest] = new string('9', 64),
        [ClaimedFactNames.InteractionKind] = "create",
    };

    private static EvidenceRecord ClaimFactsRecord(
        DateTimeOffset utc, ProtectedPayload payload, Dictionary<string, string>? facts = null) =>
        new EvidenceDraft(
            EvidenceStream.Ledger, LedgerKey, EvidenceTransitions.ClaimFacts, KatTarget, Activation, 1, utc,
            facts ?? new Dictionary<string, string>(), payload).Bind(Attempt, predecessor: null);

    // A payload over fixed ciphertext bytes, under key version 1.
    private static ProtectedPayload Payload(params byte[] ciphertext) => Payload(1, ciphertext);

    private static ProtectedPayload Payload(int keyVersion, byte[] ciphertext) =>
        ProtectedPayload.Seal(new FixedCiphertext(ciphertext), keyVersion, new byte[ciphertext.Length], []);

    private sealed class FixedCiphertext(byte[] ciphertext) : IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => [.. ciphertext];

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) =>
            throw new NotSupportedException();
    }
}
