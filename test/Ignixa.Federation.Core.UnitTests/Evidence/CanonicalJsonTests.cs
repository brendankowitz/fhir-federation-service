using System.Text;
using System.Text.Json;
using Ignixa.Federation.Core.Evidence;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>The shared canonical text: raw strings, fixed separators and the strict reader steps.</summary>
public sealed class CanonicalJsonTests
{
    [Fact]
    public void Writer_WritesStringsRawWhereAnEncoderWouldEscape()
    {
        var writer = new CanonicalJson.Writer();
        writer.StartObject();
        writer.Property("v"u8);
        writer.String("a+b<c>d&e'f`g");
        writer.EndObject();

        Encoding.ASCII.GetString(writer.WrittenSpan).ShouldBe("{\"v\":\"a+b<c>d&e'f`g\"}");
    }

    [Fact]
    public void Writer_SeparatesMembersAndElementsWithCommasOnly()
    {
        var writer = new CanonicalJson.Writer();
        writer.StartObject();
        writer.Property("a"u8);
        writer.Int64(long.MaxValue);
        writer.Property("b"u8);
        writer.StartArray();
        writer.StartObject();
        writer.EndObject();
        writer.Int64(0);
        writer.Guid(Guid.Parse("ABCDEF00-1111-2222-3333-444455556666"));
        writer.EndArray();
        writer.Property("c"u8);
        writer.StartArray();
        writer.EndArray();
        writer.EndObject();

        Encoding.ASCII.GetString(writer.WrittenSpan)
            .ShouldBe("{\"a\":9223372036854775807,\"b\":[{},0,\"abcdef00-1111-2222-3333-444455556666\"],\"c\":[]}");
    }

    [Fact]
    public void Writer_RefusesTextItCannotWriteRaw()
    {
        var writer = new CanonicalJson.Writer();

        Should.Throw<ArgumentException>(() => writer.String("a\"b"));
        Should.Throw<ArgumentException>(() => writer.String("a\\b"));
        Should.Throw<ArgumentException>(() => writer.String("\u00e9"));
        writer.WrittenSpan.Length.ShouldBe(0);
    }

    [Fact]
    public void Utc_RoundTripsEveryTick()
    {
        var time = new DateTimeOffset(2026, 12, 17, 1, 2, 3, TimeSpan.Zero).AddTicks(1234567);
        var writer = new CanonicalJson.Writer();
        writer.Utc(time);

        Encoding.ASCII.GetString(writer.WrittenSpan).ShouldBe("\"2026-12-17T01:02:03.1234567Z\"");
        Utf8JsonReader reader = CanonicalJson.Reader(writer.WrittenSpan);
        DateTimeOffset read = CanonicalJson.Utc(ref reader);
        read.ShouldBe(time);
        read.Offset.ShouldBe(TimeSpan.Zero);
    }

    [Theory]
    [InlineData("{\"a\":\"\\u0061\"}")]
    [InlineData("{\"\\u0061\":\"a\"}")]
    [InlineData("{\"b\":\"a\"}")]
    [InlineData("{\"a\":1}")]
    [InlineData("{/*c*/\"a\":\"a\"}")]
    [InlineData("{\"a\":\"a\",}")]
    [InlineData("{\"a\":\"a\"}x")]
    public void Reader_RefusesWhatTheStrictStepsRefuse(string text)
    {
        Should.Throw<InvalidDataException>(() => Read(Encoding.ASCII.GetBytes(text)))
            .Message.ShouldBe(CanonicalJson.MalformedMessage);
    }

    [Fact]
    public void Reader_RefusesNestingDeeperThanTheEvidenceDocuments()
    {
        Should.Throw<JsonException>(() =>
        {
            Utf8JsonReader reader = CanonicalJson.Reader("{\"a\":{\"b\":{\"c\":{\"d\":{}}}}}"u8);
            while (reader.Read())
            {
            }
        });
    }

    [Fact]
    public void IsPlainText_IsPrintableAsciiWithoutQuoteOrBackslash()
    {
        for (int c = 0; c <= 0x80; c++)
        {
            CanonicalJson.IsPlainText(((char)c).ToString()).ShouldBe(c is >= 0x20 and <= 0x7e and not '"' and not '\\', $"0x{c:x2}");
        }
    }

    private static string Read(byte[] utf8)
    {
        try
        {
            Utf8JsonReader reader = CanonicalJson.Reader(utf8);
            CanonicalJson.StartObject(ref reader);
            CanonicalJson.Property(ref reader, "a"u8);
            string value = CanonicalJson.String(ref reader);
            CanonicalJson.EndObject(ref reader);
            CanonicalJson.End(ref reader);
            return value;
        }
        catch (Exception failure) when (CanonicalJson.IsDecodeFailure(failure))
        {
            throw CanonicalJson.Malformed();
        }
    }
}
