using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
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

        stub.Seals.Select(seal => (seal.KeyVersion, seal.PlaintextLength)).ShouldBe([(3, Facts.Length)]);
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

    // Addendum 11, T1: the associated data the protector sees is the record binding followed by the segment's own frame
    // (scope, keyId, key version, index, count), on seal and on open alike.
    [Fact]
    public void Seal_AndOpen_BindTheSegmentAfterTheRecordBinding()
    {
        byte[] expected = [.. Aad, .. Convert.FromHexString(
            "00000007" + "73657276696365" + "00000007" + "73657276696365" + "00000004" + "00000003" + "00000004" + "00000000" + "00000004" + "00000001")];
        var stub = new StubProtector();

        ProtectedPayload payload = ProtectedPayload.Seal(stub, 3, Facts, Aad);
        payload.Open(stub, Aad).ShouldBe(Facts);

        stub.Seals.Single().AssociatedData.ShouldBe(expected);
        stub.Opens.Single().ShouldBe(expected);
        ProtectedPayload.ServiceScope.ShouldBe("service");
        ProtectedPayload.ServiceKeyId.ShouldBe("service");
    }

    [Fact]
    public void WriteTo_EmitsTheCanonicalMemberAndReadFromRoundTripsIt()
    {
        // 0xFB 0xFF encodes as "+/8=", the two characters a JSON encoder may escape.
        ProtectedPayload payload = Fixed(7, [0xFB, 0xFF]);
        byte[] json = Write(payload);

        Encoding.UTF8.GetString(json).ShouldBe("""[{"scope":"service","keyId":"service","keyVersion":7,"ciphertext":"+/8="}]""");
        ProtectedPayload read = Read(json);
        read.ShouldBe(payload);
        read.KeyVersion.ShouldBe(7);
        read.Ciphertext.ToArray().ShouldBe(new byte[] { 0xFB, 0xFF });

        // The same document split across buffer segments, anywhere, reads the same.
        for (int at = 1; at < json.Length; at++)
        {
            var reader = new Utf8JsonReader(Split(json, at));
            reader.Read();
            ProtectedPayload.ReadFrom(ref reader).ShouldBe(payload);
            reader.TokenType.ShouldBe(JsonTokenType.EndArray);
        }
    }

    [Fact]
    public void WriteTo_WritesTheCanonicalBytesWhateverTheWritersEncoder()
    {
        // 0xFB 0xFF encodes as "+/8="; the default encoder would escape "+" in a string it encodes.
        ProtectedPayload payload = Fixed(7, [0xFB, 0xFF]);
        byte[] canonical = Write(payload);
        foreach (JavaScriptEncoder encoder in new[]
        {
            JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            JavaScriptEncoder.Create(UnicodeRanges.None),
        })
        {
            var options = new JsonWriterOptions { Encoder = encoder };
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, options))
            {
                payload.WriteTo(writer);
            }

            buffer.WrittenSpan.ToArray().ShouldBe(canonical);
            Read(buffer.WrittenSpan.ToArray()).ShouldBe(payload);

            // As a member value, the value's bytes follow the separator verbatim. The name is pre-encoded, so the
            // writer's encoder touches nothing in this document.
            var member = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(member, options))
            {
                writer.WriteStartObject();
                writer.WritePropertyName(JsonEncodedText.Encode("p"));
                payload.WriteTo(writer);
                writer.WriteEndObject();
            }

            member.WrittenSpan.ToArray().ShouldBe([.. """{"p":"""u8, .. canonical, .. "}"u8]);
        }
    }

    [Fact]
    public void WriteTo_RefusesAnIndentedWriterBeforeWritingAnything()
    {
        ProtectedPayload payload = Fixed(7, [0xFB, 0xFF]);
        var options = new JsonWriterOptions { Indented = true };

        var top = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(top, options))
        {
            Should.Throw<ArgumentException>(() => payload.WriteTo(writer)).ParamName.ShouldBe("writer");
            writer.BytesPending.ShouldBe(0);
            writer.BytesCommitted.ShouldBe(0);
        }

        top.WrittenCount.ShouldBe(0);

        var member = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(member, options))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("p");
            int pending = writer.BytesPending;
            Should.Throw<ArgumentException>(() => payload.WriteTo(writer));
            writer.BytesPending.ShouldBe(pending);
            writer.BytesCommitted.ShouldBe(0);
        }
    }

    [Fact]
    public void ReadFrom_BoundsTheKeyVersionTokenBeforeParsingIt()
    {
        // The largest key version, MaxKeyVersionDigits long, reads across segment boundaries.
        ReadSegmented(SplitEvery(Document(int.MaxValue, "AAAA"), 3)).KeyVersion.ShouldBe(int.MaxValue);

        // A key version thousands of digits long, split across many segments, is refused on its length before it is
        // parsed: parsing a multi-segment number would first copy the whole token.
        ReadOnlySequence<byte> huge = SplitEvery(
            Encoding.UTF8.GetBytes($$"""[{"scope":"service","keyId":"service","keyVersion":{{new string('9', 100_000)}},"ciphertext":"AAAA"}]"""), 1_000);
        Should.Throw<InvalidDataException>(() => ReadSegmented(huge)).Message.ShouldBe(ProtectedPayload.MalformedMessage);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Should.Throw<InvalidDataException>(() => ReadSegmented(huge));
        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(64 * 1024);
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
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":""}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AB=="}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"\u002B/8="}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"%%%="}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":null}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":7}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":0,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":-1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1.0,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1e0,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":2147483648,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":"1","ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","ciphertext":"AAAA","keyVersion":1}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA","extra":1}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","key\u0056ersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"},]""")]
    [InlineData("""{"keyVersion":1,"ciphertext":"AAAA"}""")]
    [InlineData("""{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}""")]
    [InlineData("""[]""")]
    [InlineData("""[null]""")]
    [InlineData("""[["scope","service"]]""")]
    [InlineData("""[{"keyId":"service","scope":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"other","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"Service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"servic\u0065","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"subject\u0000","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":7,"keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"servic\u0065","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":null,"keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"},{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"},{"scope":"service","keyId":"a","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"},{"scope":"other","keyId":"k","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"},null]""")]
    [InlineData("null")]
    public void ReadFrom_RefusesAnythingButTheCanonicalStoredForm(string json) =>
        Should.Throw<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes(json))).Message.ShouldBe(ProtectedPayload.MalformedMessage);

    // Addendum 11, T1: a segment this build recognises but cannot open, a subject segment or a service segment under
    // another key id, fails closed with its own message; it is never skipped. The ordering check runs first, so a second
    // segment out of order is malformed (above), and one in order is unsupported.
    [Theory]
    [InlineData("""[{"scope":"subject","keyId":"k1","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"other","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"},{"scope":"subject","keyId":"k1","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"},{"scope":"service","keyId":"t","keyVersion":1,"ciphertext":"AAAA"}]""")]
    public void ReadFrom_RefusesAnUnsupportedSegmentAsUnsupported(string json)
    {
        InvalidDataException error = Should.Throw<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes(json)));

        error.Message.ShouldBe(ProtectedPayload.UnsupportedMessage);
        error.Message.ShouldNotBe(ProtectedPayload.MalformedMessage);
        error.InnerException.ShouldBeNull();
    }

    [Fact]
    public void ReadFrom_BoundsTheKeyIdBeforeComparingIt()
    {
        string longest = new('k', ProtectedPayload.MaxKeyIdLength);
        Should.Throw<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes(
            $$"""[{"scope":"service","keyId":"{{longest}}","keyVersion":1,"ciphertext":"AAAA"}]""")))
            .Message.ShouldBe(ProtectedPayload.UnsupportedMessage);
        Should.Throw<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes(
            $$"""[{"scope":"service","keyId":"{{longest}}k","keyVersion":1,"ciphertext":"AAAA"}]""")))
            .Message.ShouldBe(ProtectedPayload.MalformedMessage);
    }

    [Theory]
    [InlineData("""[ {"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{ "scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope" :"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope": "service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service" ,"keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service", "keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId" :"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId": "service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service" ,"keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service", "keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion" :1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion": 1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1 ,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1, "ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext" :"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext": "AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA" }]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"} ]""")]
    [InlineData("[{\"scope\":\"service\",\"keyId\":\"service\",\"keyVersion\":1,\n\"ciphertext\":\"AAAA\"}]")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}, {"scope":"subject","keyId":"k","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"} ,{"scope":"subject","keyId":"k","keyVersion":1,"ciphertext":"AAAA"}]""")]
    public void ReadFrom_RefusesWhitespaceBetweenTokens(string json) =>
        Should.Throw<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes(json))).Message.ShouldBe(ProtectedPayload.MalformedMessage);

    // A comment the caller's reader skips is invisible to the token stream, but it moves the next token.
    [Theory]
    [InlineData("""[/**/{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{/**/"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service",/**/"keyId":"service","keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service",/**/"keyVersion":1,"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,/**/"ciphertext":"AAAA"}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"/**/}]""")]
    [InlineData("""[{"scope":"service","keyId":"service","keyVersion":1,"ciphertext":"AAAA"}/**/]""")]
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

            reader.TokenType.ShouldBe(JsonTokenType.StartArray);
            ProtectedPayload.ReadFrom(ref reader).ShouldBe(payload);
            reader.TokenType.ShouldBe(JsonTokenType.EndArray);
        }
    }

    [Theory]
    [InlineData("[{\"scope\":\"service\",\"keyId\":\"service\",\"keyVersion\":1,\"ciphertext\":\"AAAA")]
    [InlineData("[{\"scope\":\"service\",\"keyId\":\"service\",\"keyVersion\":1,\"ciphertext\":\"AAAA\"")]
    [InlineData("[{\"scope\":\"service\",\"keyId\":\"service\",\"keyVersion\":1,\"ciph")]
    [InlineData("[{\"scope\":\"service\",\"keyId\":\"service\",\"keyVersion\":1,\"ciphertext\":\"AAAA\u0001AAA\"}")]
    [InlineData("[{\"scope\":\"service\",\"keyId\":\"service\",\"keyVersion\":1,\"ciphertext\":\"AAAA\",}")]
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
    public void ContentHash_CoversTheWholeCanonicalPayload()
    {
        var aes = new TestReplayFactProtector();
        ProtectedPayload first = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload resealed = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload sameBytesV1 = Fixed(1, [1, 2, 3]);
        ProtectedPayload sameBytesV2 = Fixed(2, [1, 2, 3]);

        RecordHash(first).ShouldBe(RecordHash(first));
        RecordHash(first).ShouldNotBe(RecordHash(resealed));
        RecordHash(sameBytesV1).ShouldNotBe(RecordHash(sameBytesV2));

        // Addendum 11, T1: the claimFactsHash binds the entire canonical payload (every segment's scope, key id, key
        // version and ciphertext), exactly the bytes the record stores.
        first.ComputeCiphertextHash().ShouldBe(RecordHash(first));
        sameBytesV1.ComputeCiphertextHash().ShouldNotBe(sameBytesV2.ComputeCiphertextHash());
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

        ProtectedPayload.CanAdoptClaimFacts(stored, candidate, claimFactsHash).ShouldBeTrue();

        stored.Ciphertext.ToArray().ShouldBe(storedBytes);
        stored.ComputeCiphertextHash().ShouldBe(claimFactsHash);
    }

    [Fact]
    public void Adoption_RefusesIdenticalCiphertextUnderAnotherKeyVersion()
    {
        // The hash covers the key version, so this pair fails it; equality refuses it as well, under either hash.
        byte[] ciphertext = [.. Facts, .. new byte[StubProtector.DefaultOverhead]];
        ProtectedPayload underV1 = Fixed(1, ciphertext);
        ProtectedPayload underV2 = Read(Document(2, Convert.ToBase64String(ciphertext)));
        string claimFactsHash = underV1.ComputeCiphertextHash();
        underV2.ComputeCiphertextHash().ShouldNotBe(claimFactsHash);

        ProtectedPayload.CanAdoptClaimFacts(underV2, underV1, claimFactsHash).ShouldBeFalse();
        ProtectedPayload.CanAdoptClaimFacts(underV1, underV2, claimFactsHash).ShouldBeFalse();
        ProtectedPayload.CanAdoptClaimFacts(underV2, underV1, underV2.ComputeCiphertextHash()).ShouldBeFalse();
    }

    [Fact]
    public void Adoption_RefusesADifferentCiphertextWhateverItDecryptsTo()
    {
        // A reseal of the same plaintext under the same key version, or under a rotated one, never adopts the frozen
        // blob: not under the writer's candidate-derived hash, and not under the stored blob's own hash either.
        var aes = new TestReplayFactProtector(2, 1);
        ProtectedPayload stored = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload resealed = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload rotated = ProtectedPayload.Seal(aes, 2, Facts, "aad-v2"u8);
        resealed.KeyVersion.ShouldBe(stored.KeyVersion);
        resealed.ShouldNotBe(stored);

        foreach (ProtectedPayload candidate in new[] { resealed, rotated })
        {
            ProtectedPayload.CanAdoptClaimFacts(stored, candidate, candidate.ComputeCiphertextHash()).ShouldBeFalse();
            ProtectedPayload.CanAdoptClaimFacts(stored, candidate, stored.ComputeCiphertextHash()).ShouldBeFalse();
        }
    }

    [Fact]
    public void Adoption_RefusesAnEqualPayloadWhoseCiphertextDoesNotMatchClaimFactsHash()
    {
        var aes = new TestReplayFactProtector();
        ProtectedPayload candidate = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        ProtectedPayload stored = Read(Document(1, Convert.ToBase64String(candidate.Ciphertext)));
        stored.ShouldBe(candidate);

        ProtectedPayload.CanAdoptClaimFacts(stored, candidate, new string('0', 64)).ShouldBeFalse();
        ProtectedPayload.CanAdoptClaimFacts(
            stored, candidate, ProtectedPayload.Seal(aes, 1, Facts, Aad).ComputeCiphertextHash()).ShouldBeFalse();
    }

    [Fact]
    public void Adoption_RefusesBadArguments()
    {
        var aes = new TestReplayFactProtector();
        ProtectedPayload payload = ProtectedPayload.Seal(aes, 1, Facts, Aad);
        string hash = payload.ComputeCiphertextHash();

        Should.Throw<ArgumentException>(() => ProtectedPayload.CanAdoptClaimFacts(payload, payload, new string('A', 64)));
        Should.Throw<ArgumentNullException>(() => ProtectedPayload.CanAdoptClaimFacts(payload, payload, null!));
        Should.Throw<ArgumentNullException>(() => ProtectedPayload.CanAdoptClaimFacts(null!, payload, hash));
        Should.Throw<ArgumentNullException>(() => ProtectedPayload.CanAdoptClaimFacts(payload, null!, hash));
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

            seal.Message.ShouldBe("The replay fact protector could not seal the protected payload.");
            open.Message.ShouldBe(
                "The protected payload could not be opened: its key version has no key, or it does not authenticate.");
            foreach (CryptographicException error in new[] { seal, open })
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
        Encoding.UTF8.GetBytes($$"""[{"scope":"service","keyId":"service","keyVersion":{{keyVersion}},"ciphertext":"{{ciphertext}}"}]""");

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

    private static ReadOnlySequence<byte> SplitEvery(byte[] bytes, int size)
    {
        var first = new Segment(bytes.AsMemory(0, size));
        Segment last = first;
        for (int start = size; start < bytes.Length; start += size)
        {
            last = last.Append(bytes.AsMemory(start, Math.Min(size, bytes.Length - start)));
        }

        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private static ProtectedPayload ReadSegmented(ReadOnlySequence<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        reader.Read();
        return ProtectedPayload.ReadFrom(ref reader);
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
    /// TEST ONLY. Records seal calls and returns the plaintext followed by a fixed overhead, or a chosen output.
    /// </summary>
    private sealed class StubProtector(
        int overhead = StubProtector.DefaultOverhead,
        byte fill = 0,
        Func<byte[], byte[]>? output = null) : IReplayFactProtector
    {
        public const int DefaultOverhead = 28;

        public List<(int KeyVersion, int PlaintextLength, byte[] AssociatedData)> Seals { get; } = [];

        public List<byte[]> Opens { get; } = [];

        public byte[]? LastOutput { get; private set; }

        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
        {
            Seals.Add((keyVersion, plaintext.Length, associatedData.ToArray()));
            byte[] sealedBytes = output is not null
                ? output(plaintext.ToArray())
                : [.. plaintext, .. Enumerable.Repeat(fill, overhead)];
            LastOutput = sealedBytes;
            return sealedBytes;
        }

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData)
        {
            Opens.Add(associatedData.ToArray());
            return sealedFacts[..^overhead].ToArray();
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
