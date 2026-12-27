using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Ledger;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

public sealed class ProtectedPayloadTests
{
    private static readonly Target Target = new(ShardAlias.Parse("k7q2"), 1, 1);
    private static readonly Guid Activation = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly string Key = new('c', 64);
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 1, 2, 3, TimeSpan.Zero);
    private static readonly byte[] Facts = "claim-facts-plaintext-marker"u8.ToArray();
    private static readonly byte[] Aad = "aad"u8.ToArray();

    [Fact]
    public void Seal_IsTheOnlyPublicConstructionAndGoesThroughTheProtector()
    {
        typeof(ProtectedPayload).GetConstructors(BindingFlags.Public | BindingFlags.Instance).ShouldBeEmpty();
        typeof(ProtectedPayload).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.ReturnType == typeof(ProtectedPayload))
            .Select(method => method.Name)
            .ShouldBe([nameof(ProtectedPayload.Seal)]);
        typeof(ProtectedPayload).GetMethod("ReadFrom", BindingFlags.NonPublic | BindingFlags.Static).ShouldNotBeNull();

        var stub = new StubProtector();
        ProtectedPayload payload = ProtectedPayload.Seal(stub, 3, Facts, Aad);

        stub.Seals.ShouldBe([(3, Facts.Length, Aad.Length)]);
        payload.KeyVersion.ShouldBe(3);
        payload.Ciphertext.ToArray().ShouldBe(stub.LastOutput);

        var aes = new TestReplayFactProtector();
        ProtectedPayload sealedFacts = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        Contains(sealedFacts.Ciphertext, Facts).ShouldBeFalse();
        sealedFacts.Open(aes, Aad).ShouldBe(Facts);
        Should.Throw<CryptographicException>(() => sealedFacts.Open(aes, "other"u8));
    }

    [Fact]
    public void Seal_RefusesBadArgumentsAndPropagatesProtectorFailure()
    {
        var stub = new StubProtector();
        Should.Throw<ArgumentNullException>(() => ProtectedPayload.Seal(null!, 1, Facts, Aad));
        Should.Throw<ArgumentOutOfRangeException>(() => ProtectedPayload.Seal(stub, 0, Facts, Aad));
        Should.Throw<ArgumentOutOfRangeException>(() => ProtectedPayload.Seal(stub, -1, Facts, Aad));
        stub.Seals.ShouldBeEmpty();
        Should.Throw<CryptographicException>(() => ProtectedPayload.Seal(new TestReplayFactProtector(1), 2, Facts, Aad));
        Should.Throw<CryptographicException>(() => ProtectedPayload.Seal(new StubProtector(output: _ => []), 1, Facts, Aad));
        Should.Throw<CryptographicException>(() => ProtectedPayload.Seal(new StubProtector(output: _ => null!), 1, Facts, Aad));
    }

    [Fact]
    public void Seal_BoundsThePlaintextBeforeSealingAtTheEdge()
    {
        var stub = new StubProtector();
        ProtectedPayload.Seal(stub, 1, new byte[ProtectedPayload.MaxPlaintextBytes], Aad)
            .Length.ShouldBe(ProtectedPayload.MaxPlaintextBytes + StubProtector.DefaultOverhead);

        var refused = new StubProtector();
        Should.Throw<ArgumentException>(
            () => ProtectedPayload.Seal(refused, 1, new byte[ProtectedPayload.MaxPlaintextBytes + 1], Aad));
        refused.Seals.ShouldBeEmpty();
    }

    [Fact]
    public void Seal_BoundsTheProtectorOutputAtTheEdge()
    {
        byte[] plaintext = new byte[ProtectedPayload.MaxPlaintextBytes];
        var atLimit = new StubProtector(overhead: ProtectedPayload.MaxSealOverheadBytes);
        ProtectedPayload.Seal(atLimit, 1, plaintext, Aad).Length.ShouldBe(ProtectedPayload.MaxCiphertextBytes);

        var overLimit = new StubProtector(overhead: ProtectedPayload.MaxSealOverheadBytes + 1);
        Should.Throw<CryptographicException>(() => ProtectedPayload.Seal(overLimit, 1, plaintext, Aad));
    }

    [Fact]
    public void Seal_CopiesTheProtectorOutputAndExposesItReadOnly()
    {
        var stub = new StubProtector();
        ProtectedPayload payload = ProtectedPayload.Seal(stub, 1, Facts, Aad);
        byte[] before = payload.Ciphertext.ToArray();

        stub.LastOutput![0] ^= 0xFF;

        payload.Ciphertext.ToArray().ShouldBe(before);
        typeof(ProtectedPayload).GetProperty(nameof(ProtectedPayload.Ciphertext))!.PropertyType
            .ShouldBe(typeof(ReadOnlySpan<byte>));
        typeof(ProtectedPayload).GetProperties().ShouldAllBe(property => !property.CanWrite);

        // No public property hands out a memory or array that could reach the payload's own bytes.
        typeof(ProtectedPayload).GetProperties()
            .Select(property => property.PropertyType)
            .ShouldAllBe(type => type != typeof(ReadOnlyMemory<byte>) && type != typeof(Memory<byte>) && type != typeof(byte[]));
    }

    [Fact]
    public void Seal_BoundsTheOverheadRelativeToThePlaintextAtTheEdge()
    {
        var atLimit = new StubProtector(overhead: ProtectedPayload.MaxSealOverheadBytes);
        ProtectedPayload.Seal(atLimit, 1, Facts, Aad).Length.ShouldBe(Facts.Length + ProtectedPayload.MaxSealOverheadBytes);

        // Far below the absolute ciphertext bound, but one byte more overhead than a protector may add.
        var overLimit = new StubProtector(overhead: ProtectedPayload.MaxSealOverheadBytes + 1);
        Should.Throw<CryptographicException>(() => ProtectedPayload.Seal(overLimit, 1, Facts, Aad));
        Should.Throw<CryptographicException>(() => ProtectedPayload.Seal(overLimit, 1, [], Aad));
    }

    [Fact]
    public void WriteTo_EmitsTheCanonicalMemberAndReadFromRoundTripsIt()
    {
        // 0xFB 0xFF encodes as "+/8=", the two characters a JSON encoder may escape.
        ProtectedPayload payload = Fixed(7, [0xFB, 0xFF]);
        byte[] json = Write(payload);

        Encoding.UTF8.GetString(json).ShouldBe("""{"keyVersion":7,"ciphertext":"+/8="}""");
        ProtectedPayload read = Read(json);
        read.ShouldBe(payload);
        read.KeyVersion.ShouldBe(7);
        read.Ciphertext.ToArray().ShouldBe(new byte[] { 0xFB, 0xFF });

        // The same document split across buffer segments reads the same.
        var reader = new Utf8JsonReader(Split(json, 20));
        reader.Read();
        ProtectedPayload.ReadFrom(ref reader).ShouldBe(payload);
        reader.TokenType.ShouldBe(JsonTokenType.EndObject);
    }

    [Fact]
    public void ReadFrom_BoundsTheStoredCiphertextAtTheEdge()
    {
        Read(Document(1, Convert.ToBase64String(new byte[ProtectedPayload.MaxCiphertextBytes])))
            .Length.ShouldBe(ProtectedPayload.MaxCiphertextBytes);

        // One byte over the limit has the same encoded length as the limit, so the decoded length refuses it.
        string overByOne = Convert.ToBase64String(new byte[ProtectedPayload.MaxCiphertextBytes + 1]);
        overByOne.Length.ShouldBe(ProtectedPayload.MaxEncodedCiphertextLength);
        Should.Throw<InvalidDataException>(() => Read(Document(1, overByOne)));

        // Anything longer is refused on its encoded length, before a decode buffer is allocated.
        byte[] tooLong = Document(1, Convert.ToBase64String(new byte[ProtectedPayload.MaxCiphertextBytes + 3]));
        Should.Throw<InvalidDataException>(() => Read(tooLong));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Should.Throw<InvalidDataException>(() => Read(tooLong));
        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(64 * 1024);
    }

    [Theory]
    [InlineData("""{"keyVersion":1,"ciphertext":""}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":"AB=="}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":"AA"}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":"AAAA AAAA"}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":"\u002B/8="}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":"%%%="}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":null}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":7}""")]
    [InlineData("""{"keyVersion":0,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":-1,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":1.0,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":1e0,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":2147483648,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":"1","ciphertext":"AAAA"}""")]
    [InlineData("""{"ciphertext":"AAAA","keyVersion":1}""")]
    [InlineData("""{"keyVersion":1}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":"AAAA","extra":1}""")]
    [InlineData("""{"key\u0056ersion":1,"ciphertext":"AAAA"}""")]
    [InlineData("""["keyVersion",1]""")]
    [InlineData("null")]
    public void ReadFrom_RefusesAnythingButTheCanonicalStoredForm(string json) =>
        Should.Throw<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("""{ "keyVersion":1,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion" :1,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion": 1,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":1 ,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":1, "ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":1,"ciphertext" :"AAAA"}""")]
    [InlineData("""{"keyVersion":1,"ciphertext": "AAAA"}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":"AAAA" }""")]
    [InlineData("{\"keyVersion\":1,\n\"ciphertext\":\"AAAA\"}")]
    public void ReadFrom_RefusesWhitespaceBetweenTokens(string json) =>
        Should.Throw<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes(json)));

    // A comment the caller's reader skips is invisible to the token stream, but it moves the next token.
    [Theory]
    [InlineData("""{/**/"keyVersion":1,"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":1,/**/"ciphertext":"AAAA"}""")]
    [InlineData("""{"keyVersion":1,"ciphertext":"AAAA"/**/}""")]
    public void ReadFrom_RefusesACommentTheReaderSkips(string json)
    {
        Should.Throw<InvalidDataException>(() =>
        {
            var reader = new Utf8JsonReader(
                Encoding.UTF8.GetBytes(json), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
            reader.Read();
            return ProtectedPayload.ReadFrom(ref reader);
        });

        Should.Throw<InvalidDataException>(() =>
        {
            var reader = new Utf8JsonReader(
                Encoding.UTF8.GetBytes(json), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow });
            reader.Read();
            return ProtectedPayload.ReadFrom(ref reader);
        });
    }

    // Positions are relative to the value's own start, wherever the record puts it, and hold across buffer segments.
    [Fact]
    public void ReadFrom_ReadsTheCanonicalValueInsideARecordAtAnySegmentBoundary()
    {
        ProtectedPayload payload = Fixed(12, [0xFB, 0xFF, 0x01, 0x02]);
        byte[] record = [.. """{"formatVersion":1,"protectedPayload":"""u8, .. Write(payload), .. "}"u8];

        for (int at = 1; at < record.Length; at++)
        {
            var reader = new Utf8JsonReader(Split(record, at));
            for (int token = 0; token < 5; token++)
            {
                reader.Read();
            }

            reader.TokenType.ShouldBe(JsonTokenType.StartObject);
            ProtectedPayload.ReadFrom(ref reader).ShouldBe(payload);
            reader.TokenType.ShouldBe(JsonTokenType.EndObject);
        }
    }

    [Theory]
    [InlineData("{\"keyVersion\":1,\"ciphertext\":\"AAAA")]
    [InlineData("{\"keyVersion\":1,\"ciphertext\":\"AAAA\"")]
    [InlineData("{\"keyVersion\":1,\"ciph")]
    [InlineData("{\"keyVersion\":1,\"ciphertext\":\"AAAA\u0001AAA\"}")]
    [InlineData("{\"keyVersion\":1,\"ciphertext\":\"AAAA\",}")]
    public void ReadFrom_TurnsMalformedJsonIntoTheFixedErrorWithoutTheReadersDetail(string json)
    {
        InvalidDataException error = Should.Throw<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes(json)));

        error.Message.ShouldBe("The stored protected payload is malformed or out of bounds.");
        error.InnerException.ShouldBeNull();
    }

    [Fact]
    public void Redaction_NamesOnlyTheKeyVersionAndLength()
    {
        var aes = new TestReplayFactProtector();
        ProtectedPayload payload = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        string base64 = Convert.ToBase64String(payload.Ciphertext);
        string hex = Convert.ToHexString(payload.Ciphertext);
        string plaintext = Encoding.UTF8.GetString(Facts);

        foreach (string text in new[] { payload.ToString(), ClaimFactsDraft(payload).ToString() })
        {
            text.ShouldNotContain(base64);
            text.ShouldNotContain(hex, Case.Insensitive);
            text.ShouldNotContain(plaintext);
        }

        payload.ToString().ShouldBe($"ProtectedPayload {{ KeyVersion = 1, Length = {payload.Length}, Ciphertext = <redacted> }}");
        typeof(ProtectedPayload).GetCustomAttribute<DebuggerDisplayAttribute>()!.Value.ShouldBe("{ToString(),nq}");
        typeof(ProtectedPayload).GetProperty(nameof(ProtectedPayload.Ciphertext))!
            .GetCustomAttribute<DebuggerBrowsableAttribute>()!.State.ShouldBe(DebuggerBrowsableState.Never);

        // Failures name the rule, never the bytes.
        var oversized = new StubProtector(overhead: ProtectedPayload.MaxSealOverheadBytes + 1, fill: 0x41);
        byte[] big = Encoding.UTF8.GetBytes(new string('Z', ProtectedPayload.MaxPlaintextBytes));
        string sealMessage = Should.Throw<CryptographicException>(() => ProtectedPayload.Seal(oversized, 1, big, Aad)).Message;
        string planMessage = Should.Throw<ArgumentException>(
            () => ProtectedPayload.Seal(oversized, 1, [.. big, (byte)'Z'], Aad)).Message;
        string readMessage = Should.Throw<InvalidDataException>(() => Read(Document(1, "AB=="))).Message;
        foreach (string message in new[] { sealMessage, planMessage, readMessage })
        {
            message.ShouldNotContain("ZZZZ");
            message.ShouldNotContain("AAAA");
            message.ShouldNotContain("AB==");
        }
    }

    [Fact]
    public void ContentHash_CoversTheCiphertextAndTheKeyVersion()
    {
        var aes = new TestReplayFactProtector();
        ProtectedPayload first = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload resealed = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload sameBytesV1 = Fixed(1, [1, 2, 3]);
        ProtectedPayload sameBytesV2 = Fixed(2, [1, 2, 3]);

        RecordHash(first).ShouldBe(RecordHash(first));
        RecordHash(first).ShouldNotBe(RecordHash(resealed));
        RecordHash(sameBytesV1).ShouldNotBe(RecordHash(sameBytesV2));

        // The claimFactsHash binds the ciphertext alone.
        first.ComputeCiphertextHash().ShouldBe(Convert.ToHexStringLower(SHA256.HashData(first.Ciphertext)));
        sameBytesV1.ComputeCiphertextHash().ShouldBe(sameBytesV2.ComputeCiphertextHash());
        first.ComputeCiphertextHash().ShouldNotBe(resealed.ComputeCiphertextHash());
    }

    [Fact]
    public void Draft_AllowsAndRequiresThePayloadOnlyOnTheLedgerClaimFactsRecord()
    {
        ProtectedPayload payload = Fixed(1, [1, 2, 3]);
        ClaimFactsDraft(payload).Payload.ShouldBe(payload);
        EvidenceTransitions.IsKnown(EvidenceStream.Ledger, EvidenceTransitions.ClaimFacts).ShouldBeTrue();
        EvidenceTransitions.IsKnown(EvidenceStream.Placement, EvidenceTransitions.ClaimFacts).ShouldBeFalse();

        Should.Throw<ArgumentException>(() => ClaimFactsDraft(null));
        Should.Throw<ArgumentOutOfRangeException>(
            () => Draft(EvidenceStream.Ledger, EvidenceTransitions.ClaimFacts, payload, sequence: 2));
        Draft(EvidenceStream.Ledger, EvidenceTransitions.Claimed, null, sequence: 2).Sequence.ShouldBe(2);
        foreach (string transition in new[]
        {
            EvidenceTransitions.Claimed, EvidenceTransitions.Dispatched, EvidenceTransitions.Completed,
            EvidenceTransitions.Unknown, EvidenceTransitions.Resolved,
        })
        {
            Draft(EvidenceStream.Ledger, transition, null).Payload.ShouldBeNull();
            Should.Throw<ArgumentException>(() => Draft(EvidenceStream.Ledger, transition, payload));
        }

        foreach (string transition in new[]
        {
            EvidenceTransitions.Assigned, EvidenceTransitions.Reserved, EvidenceTransitions.Committed,
            EvidenceTransitions.Retired, EvidenceTransitions.ClaimFacts,
        })
        {
            Should.Throw<ArgumentException>(() => Draft(EvidenceStream.Placement, transition, payload));
        }
    }

    [Fact]
    public void Draft_EqualityIncludesThePayloadBytesAndKeyVersion()
    {
        ProtectedPayload payload = Fixed(1, [1, 2, 3]);
        ClaimFactsDraft(payload).ShouldBe(ClaimFactsDraft(Fixed(1, [1, 2, 3])));
        ClaimFactsDraft(payload).GetHashCode().ShouldBe(ClaimFactsDraft(Fixed(1, [1, 2, 3])).GetHashCode());
        ClaimFactsDraft(payload).ShouldNotBe(ClaimFactsDraft(Fixed(1, [1, 2, 4])));
        ClaimFactsDraft(payload).ShouldNotBe(ClaimFactsDraft(Fixed(2, [1, 2, 3])));
    }

    [Fact]
    public void Adoption_AdoptsAByteIdenticalStoredBlobUnderTheCandidateHashAndKeepsTheStoredPayload()
    {
        // The writer's call: the expected hash is the candidate's, the frozen ClaimFacts draft's.
        var aes = new TestReplayFactProtector();
        ProtectedPayload candidate = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        string claimFactsHash = candidate.ComputeCiphertextHash();
        byte[] storedBytes = candidate.Ciphertext.ToArray();
        ProtectedPayload stored = Read(Document(1, Convert.ToBase64String(storedBytes)));

        ProtectedPayload.CanAdoptClaimFacts(stored, Aad, candidate, Aad, claimFactsHash, aes).ShouldBeTrue();

        stored.Ciphertext.ToArray().ShouldBe(storedBytes);
        stored.ComputeCiphertextHash().ShouldBe(claimFactsHash);
    }

    [Fact]
    public void Adoption_RefusesAResealedCandidateUnderTheCandidateHashWithoutOpening()
    {
        // The writer's call: a candidate resealed over the same plaintext, or under a rotated key version, never
        // adopts the frozen blob, because its own hash cannot match the stored ciphertext.
        var aes = new TestReplayFactProtector(2, 1);
        var counting = new StubProtector(inner: aes);
        ProtectedPayload stored = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload resealed = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload rotated = ProtectedPayload.Seal(aes, 2, Facts, "aad-v2"u8);
        resealed.ShouldNotBe(stored);

        ProtectedPayload.CanAdoptClaimFacts(stored, Aad, resealed, Aad, resealed.ComputeCiphertextHash(), counting)
            .ShouldBeFalse();
        ProtectedPayload.CanAdoptClaimFacts(stored, Aad, rotated, "aad-v2"u8, rotated.ComputeCiphertextHash(), counting)
            .ShouldBeFalse();
        counting.Opens.ShouldBe(0);
    }

    [Fact]
    public void Adoption_PlaintextComparisonIsDefenceInDepthWhenTheHashMatchesTheStoredBlob()
    {
        // Not a writer call: the stored blob's own hash is passed directly, so only the plaintext comparison decides.
        var aes = new TestReplayFactProtector();
        ProtectedPayload stored = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload candidate = ProtectedPayload.Seal(aes, 1, [.. Facts, 0], Aad);
        byte[] sameLength = [.. Facts];
        sameLength[^1] ^= 1;
        ProtectedPayload sameLengthCandidate = ProtectedPayload.Seal(aes, 1, sameLength, Aad);

        ProtectedPayload.CanAdoptClaimFacts(stored, Aad, candidate, Aad, stored.ComputeCiphertextHash(), aes).ShouldBeFalse();
        ProtectedPayload.CanAdoptClaimFacts(stored, Aad, sameLengthCandidate, Aad, stored.ComputeCiphertextHash(), aes)
            .ShouldBeFalse();
    }

    [Fact]
    public void Adoption_RefusesAStoredCiphertextThatDoesNotMatchClaimFactsHashWithoutOpeningIt()
    {
        var aes = new TestReplayFactProtector();
        var counting = new StubProtector(inner: aes);
        ProtectedPayload stored = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload candidate = ProtectedPayload.Seal(aes, 1, Facts, Aad);

        ProtectedPayload.CanAdoptClaimFacts(stored, Aad, candidate, Aad, candidate.ComputeCiphertextHash(), counting)
            .ShouldBeFalse();
        ProtectedPayload.CanAdoptClaimFacts(stored, Aad, candidate, Aad, new string('0', 64), counting).ShouldBeFalse();
        counting.Opens.ShouldBe(0);
    }

    [Fact]
    public void Adoption_TreatsAPayloadThatDoesNotOpenAsUnavailable()
    {
        var aes = new TestReplayFactProtector();
        ProtectedPayload candidate = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        byte[] tampered = ProtectedPayload.Seal(aes, 1, Facts, Aad).Ciphertext.ToArray();
        tampered[^1] ^= 1;
        ProtectedPayload stored = Read(Document(1, Convert.ToBase64String(tampered)));

        Should.Throw<CryptographicException>(
            () => ProtectedPayload.CanAdoptClaimFacts(stored, Aad, candidate, Aad, stored.ComputeCiphertextHash(), aes));
        Should.Throw<CryptographicException>(
            () => ProtectedPayload.CanAdoptClaimFacts(candidate, "other"u8, candidate, Aad, candidate.ComputeCiphertextHash(), aes));
        Should.Throw<ArgumentException>(
            () => ProtectedPayload.CanAdoptClaimFacts(candidate, Aad, candidate, Aad, new string('A', 64), aes));
        Should.Throw<ArgumentNullException>(
            () => ProtectedPayload.CanAdoptClaimFacts(candidate, Aad, candidate, Aad, null!, aes));
    }

    [Fact]
    public void ProtectorFailures_SurfaceWithAFixedMessageAndNoInnerException()
    {
        const string Secret = "plaintext-secret-7f3a";
        var aes = new TestReplayFactProtector();
        ProtectedPayload sealedPayload = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        foreach (Exception failure in new Exception[]
        {
            new CryptographicException($"key 1 failed for {Secret}", new InvalidOperationException(Secret)),
            new InvalidOperationException(Secret),
        })
        {
            var throwing = new ThrowingProtector(failure);

            CryptographicException seal = Should.Throw<CryptographicException>(
                () => ProtectedPayload.Seal(throwing, 1, Facts, Aad));
            CryptographicException open = Should.Throw<CryptographicException>(() => sealedPayload.Open(throwing, Aad));
            CryptographicException adopt = Should.Throw<CryptographicException>(() => ProtectedPayload.CanAdoptClaimFacts(
                sealedPayload, Aad, sealedPayload, Aad, sealedPayload.ComputeCiphertextHash(), throwing));

            seal.Message.ShouldBe("The replay fact protector could not seal the protected payload.");
            open.Message.ShouldBe(
                "The protected payload could not be opened: its key version has no key, or it does not authenticate.");
            adopt.Message.ShouldBe(open.Message);
            foreach (CryptographicException error in new[] { seal, open, adopt })
            {
                error.ShouldNotBeSameAs(failure);
                error.InnerException.ShouldBeNull();
                error.ToString().ShouldNotContain(Secret);
            }
        }
    }

    [Fact]
    public void ProtectorCancellation_PropagatesUnchanged()
    {
        var aes = new TestReplayFactProtector();
        ProtectedPayload sealedPayload = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        foreach (OperationCanceledException cancelled in new[] { new OperationCanceledException(), new TaskCanceledException() })
        {
            var throwing = new ThrowingProtector(cancelled);

            Should.Throw<OperationCanceledException>(() => ProtectedPayload.Seal(throwing, 1, Facts, Aad))
                .ShouldBeSameAs(cancelled);
            Should.Throw<OperationCanceledException>(() => sealedPayload.Open(throwing, Aad)).ShouldBeSameAs(cancelled);
            Should.Throw<OperationCanceledException>(() => ProtectedPayload.CanAdoptClaimFacts(
                sealedPayload, Aad, sealedPayload, Aad, sealedPayload.ComputeCiphertextHash(), throwing))
                .ShouldBeSameAs(cancelled);
        }
    }

    private static EvidenceDraft ClaimFactsDraft(ProtectedPayload? payload) =>
        Draft(EvidenceStream.Ledger, EvidenceTransitions.ClaimFacts, payload);

    private static EvidenceDraft Draft(
        EvidenceStream stream, string transition, ProtectedPayload? payload, long sequence = 1) =>
        new(stream, Key, transition, Target, Activation, sequence, Now, new Dictionary<string, string>(), payload);

    private static ProtectedPayload Fixed(int keyVersion, byte[] ciphertext) =>
        ProtectedPayload.Seal(new StubProtector(output: _ => ciphertext), keyVersion, [], []);

    private static byte[] Write(ProtectedPayload payload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            payload.WriteTo(writer);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static string RecordHash(ProtectedPayload payload) => Convert.ToHexStringLower(SHA256.HashData(Write(payload)));

    private static byte[] Document(int keyVersion, string ciphertext) =>
        Encoding.UTF8.GetBytes($$"""{"keyVersion":{{keyVersion}},"ciphertext":"{{ciphertext}}"}""");

    private static ProtectedPayload Read(byte[] json)
    {
        var reader = new Utf8JsonReader(json);
        reader.Read();
        return ProtectedPayload.ReadFrom(ref reader);
    }

    private static bool Contains(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) => haystack.IndexOf(needle) >= 0;

    private static ReadOnlySequence<byte> Split(byte[] bytes, int at)
    {
        var first = new Segment(bytes.AsMemory(0, at));
        Segment last = first.Append(bytes.AsMemory(at));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    /// <summary>
    /// TEST ONLY. Records seal calls and returns the plaintext followed by a fixed overhead, or a chosen output; or
    /// counts calls to another protector.
    /// </summary>
    private sealed class StubProtector(
        int overhead = StubProtector.DefaultOverhead,
        byte fill = 0,
        Func<byte[], byte[]>? output = null,
        IReplayFactProtector? inner = null) : IReplayFactProtector
    {
        public const int DefaultOverhead = 28;

        public List<(int KeyVersion, int PlaintextLength, int AadLength)> Seals { get; } = [];

        public int Opens { get; private set; }

        public byte[]? LastOutput { get; private set; }

        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
        {
            Seals.Add((keyVersion, plaintext.Length, associatedData.Length));
            if (inner is not null)
            {
                return inner.Seal(keyVersion, plaintext, associatedData);
            }

            byte[] sealedBytes = output is not null
                ? output(plaintext.ToArray())
                : [.. plaintext, .. Enumerable.Repeat(fill, overhead)];
            LastOutput = sealedBytes;
            return sealedBytes;
        }

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData)
        {
            Opens++;
            return inner is not null ? inner.Open(keyVersion, sealedFacts, associatedData) : sealedFacts[..^overhead].ToArray();
        }
    }

    /// <summary>TEST ONLY. Throws the given exception from every seal and open.</summary>
    private sealed class ThrowingProtector(Exception failure) : IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => throw failure;

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw failure;
    }
}
