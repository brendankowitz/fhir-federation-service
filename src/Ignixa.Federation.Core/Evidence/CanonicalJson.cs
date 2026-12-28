using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>
/// The canonical JSON text shared by the evidence documents: the raw writer the encoders use and the strict reader
/// steps the decoders use. See <see cref="EvidenceFormat"/>; version 1 is a stable candidate, changed only by an explicit
/// design ruling with updated vectors and an impact assessment.
/// </summary>
/// <remarks>
/// <para>
/// The text is UTF-8 with no byte order mark and no insignificant whitespace. Members appear in one fixed order per
/// document, optional members are omitted rather than written as null, integers are plain decimal digits, GUIDs use
/// the lowercase <c>D</c> form and times use <see cref="UtcFormat"/>. Every string is printable ASCII without
/// <c>"</c> or <c>\</c> (<see cref="IsPlainText(string)"/>), so it is written byte for byte, never escaped.
/// </para>
/// <para>
/// The writer emits bytes itself rather than through <see cref="Utf8JsonWriter"/>, whose default encoder escapes
/// characters such as <c>+</c> and <c>&lt;</c>; following <see cref="ProtectedPayload.WriteTo"/>, no encoder decides
/// the stored form. The reader refuses comments, trailing commas, nesting deeper than <see cref="MaxDepth"/>,
/// escaped names or strings and any member other than the expected one at each position. It does not police
/// whitespace or other alternative spellings: each decoder re-encodes what it read and requires the result to equal
/// the stored bytes, which refuses every non-canonical text at once.
/// </para>
/// </remarks>
internal static class CanonicalJson
{
    /// <summary>The one message of every decode failure, so no stored byte or position leaks.</summary>
    internal const string MalformedMessage = "The stored evidence document is malformed, out of bounds or does not match its receipt.";

    /// <summary>The time format: UTC, seven fractional digits, so ticks round-trip exactly.</summary>
    internal const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    /// <summary>The deepest nesting any evidence document uses: a manifest member's predecessor object.</summary>
    internal const int MaxDepth = 4;

    /// <summary>
    /// Whether <paramref name="value"/> is printable ASCII (0x20 to 0x7E) without <c>"</c> or <c>\</c>: the only text
    /// a canonical string may hold, which is also the v1 fact character set.
    /// </summary>
    internal static bool IsPlainText(string value)
    {
        foreach (char c in value)
        {
            if (c is < ' ' or > '~' or '"' or '\\')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Refuses a stored document holding any byte outside printable ASCII (0x20 to 0x7E): a byte order mark, a control
    /// byte or any non-ASCII byte, including invalid UTF-8, which the reader would otherwise report as another exception.
    /// Every canonical document is printable ASCII throughout, so this refuses nothing canonical.
    /// </summary>
    internal static void ExpectPrintableAscii(ReadOnlySpan<byte> utf8) =>
        Expect(utf8.IndexOfAnyExceptInRange((byte)' ', (byte)'~') < 0);

    /// <summary>Creates the strict reader over one stored document.</summary>
    internal static Utf8JsonReader Reader(ReadOnlySpan<byte> utf8) =>
        new(utf8, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
            MaxDepth = MaxDepth,
        });

    /// <summary>Reads the start of an object.</summary>
    internal static void StartObject(ref Utf8JsonReader reader) => Expect(reader.Read() && reader.TokenType == JsonTokenType.StartObject);

    /// <summary>Reads the end of an object.</summary>
    internal static void EndObject(ref Utf8JsonReader reader) => Expect(reader.Read() && reader.TokenType == JsonTokenType.EndObject);

    /// <summary>Reads the start of an array.</summary>
    internal static void StartArray(ref Utf8JsonReader reader) => Expect(reader.Read() && reader.TokenType == JsonTokenType.StartArray);

    /// <summary>
    /// Reads the end of the array when it comes next; otherwise leaves the reader where it was, before the next element.
    /// </summary>
    internal static bool TryEndArray(ref Utf8JsonReader reader) => TryEnd(ref reader, JsonTokenType.EndArray);

    /// <summary>
    /// Reads the end of the object when it comes next; otherwise leaves the reader where it was, before the next member.
    /// </summary>
    internal static bool TryEndObject(ref Utf8JsonReader reader) => TryEnd(ref reader, JsonTokenType.EndObject);

    /// <summary>Requires the document to end after its root object, with nothing but the end of the input.</summary>
    internal static void End(ref Utf8JsonReader reader) => Expect(!reader.Read());

    /// <summary>Reads the member name <paramref name="name"/>, unescaped, as the next token.</summary>
    internal static void Property(ref Utf8JsonReader reader, ReadOnlySpan<byte> name) => Expect(TryProperty(ref reader, name));

    /// <summary>
    /// Reads the member name <paramref name="name"/> when it is the next token; otherwise leaves the reader where it was.
    /// An escaped name is never <paramref name="name"/>.
    /// </summary>
    internal static bool TryProperty(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        Utf8JsonReader peek = reader;
        if (peek.Read() && peek.TokenType == JsonTokenType.PropertyName && !peek.ValueIsEscaped && peek.ValueTextEquals(name))
        {
            reader = peek;
            return true;
        }

        return false;
    }

    /// <summary>Reads the next member name, unescaped, and returns it.</summary>
    internal static string PropertyName(ref Utf8JsonReader reader)
    {
        Expect(reader.Read() && reader.TokenType == JsonTokenType.PropertyName && !reader.ValueIsEscaped);
        return reader.GetString()!;
    }

    /// <summary>Reads an unescaped string value.</summary>
    internal static string String(ref Utf8JsonReader reader)
    {
        Expect(reader.Read() && reader.TokenType == JsonTokenType.String && !reader.ValueIsEscaped);
        return reader.GetString()!;
    }

    /// <summary>Reads an integer value that fits <see cref="long"/>; a fraction or exponent is refused.</summary>
    internal static long Int64(ref Utf8JsonReader reader)
    {
        Expect(reader.Read() && reader.TokenType == JsonTokenType.Number);
        Expect(reader.TryGetInt64(out long value));
        return value;
    }

    /// <summary>Reads a GUID in the <c>D</c> form. Its case is checked by the decoder's re-encoding.</summary>
    internal static Guid Guid(ref Utf8JsonReader reader)
    {
        Expect(System.Guid.TryParseExact(String(ref reader), "D", out Guid value));
        return value;
    }

    /// <summary>Reads a time in <see cref="UtcFormat"/> as a zero-offset value.</summary>
    internal static DateTimeOffset Utc(ref Utf8JsonReader reader)
    {
        Expect(DateTime.TryParseExact(
            String(ref reader), UtcFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime value));
        return new DateTimeOffset(value, TimeSpan.Zero);
    }

    /// <summary>Throws the fixed decode failure unless <paramref name="condition"/> holds.</summary>
    internal static void Expect(bool condition)
    {
        if (!condition)
        {
            throw Malformed();
        }
    }

    /// <summary>The fixed decode failure: no inner exception, no stored byte or position.</summary>
    internal static InvalidDataException Malformed() => new(MalformedMessage);

    /// <summary>
    /// Whether <paramref name="failure"/> is one a decoder maps to <see cref="Malformed"/>: the reader's own
    /// rejection, a constructor's refusal of a decoded value or the payload reader's refusal. Anything else is a bug
    /// and propagates.
    /// </summary>
    internal static bool IsDecodeFailure(Exception failure) =>
        failure is JsonException or ArgumentException or InvalidDataException or FormatException or OverflowException;

    private static bool TryEnd(ref Utf8JsonReader reader, JsonTokenType end)
    {
        Utf8JsonReader peek = reader;
        if (peek.Read() && peek.TokenType == end)
        {
            reader = peek;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Writes one canonical document byte for byte. Separators are placed by the writer: a comma precedes every member
    /// or array element after the first.
    /// </summary>
    internal sealed class Writer
    {
        private readonly ArrayBufferWriter<byte> _buffer = new();
        private bool _separate;

        /// <summary>Gets the bytes written so far.</summary>
        public ReadOnlySpan<byte> WrittenSpan => _buffer.WrittenSpan;

        /// <summary>Writes <c>{</c>.</summary>
        public void StartObject() => Open((byte)'{');

        /// <summary>Writes <c>}</c>.</summary>
        public void EndObject() => Close((byte)'}');

        /// <summary>Writes <c>[</c>.</summary>
        public void StartArray() => Open((byte)'[');

        /// <summary>Writes <c>]</c>.</summary>
        public void EndArray() => Close((byte)']');

        /// <summary>Writes <c>"name":</c>; the value follows.</summary>
        public void Property(ReadOnlySpan<byte> name)
        {
            Separator();
            Append((byte)'"');
            Append(name);
            Append("\":"u8);
            _separate = false;
        }

        /// <summary>Writes <c>"name":</c> for a name that is data, such as a fact key; the value follows.</summary>
        /// <exception cref="ArgumentException"><paramref name="name"/> is not plain text; see <see cref="IsPlainText(string)"/>.</exception>
        public void Property(string name)
        {
            String(name);
            Append((byte)':');
            _separate = false;
        }

        /// <summary>Writes a string value raw, which only plain text permits.</summary>
        /// <exception cref="ArgumentException"><paramref name="value"/> is not plain text; see <see cref="IsPlainText(string)"/>.</exception>
        public void String(string value)
        {
            if (!IsPlainText(value))
            {
                // The values come from validated evidence types, so this is a bug in a constructor's checks.
                throw new ArgumentException("Only printable ASCII without '\"' or '\\' can be written canonically.", nameof(value));
            }

            Separator();
            Span<byte> bytes = _buffer.GetSpan(value.Length + 2);
            bytes[0] = (byte)'"';
            for (int i = 0; i < value.Length; i++)
            {
                bytes[i + 1] = (byte)value[i];
            }

            bytes[value.Length + 1] = (byte)'"';
            _buffer.Advance(value.Length + 2);
            _separate = true;
        }

        /// <summary>Writes an integer as plain decimal digits.</summary>
        public void Int64(long value)
        {
            Separator();
            Span<byte> digits = _buffer.GetSpan(20);
            bool formatted = Utf8Formatter.TryFormat(value, digits, out int written);
            System.Diagnostics.Debug.Assert(formatted, "A long has at most 20 characters.");
            _buffer.Advance(written);
            _separate = true;
        }

        /// <summary>Writes a GUID in the lowercase <c>D</c> form.</summary>
        public void Guid(Guid value) => String(value.ToString("D"));

        /// <summary>Writes a zero-offset time in <see cref="UtcFormat"/>.</summary>
        public void Utc(DateTimeOffset value) => String(value.UtcDateTime.ToString(UtcFormat, CultureInfo.InvariantCulture));

        /// <summary>Writes a value that is already canonical bytes, such as a protected payload.</summary>
        public void RawValue(ReadOnlySpan<byte> canonical)
        {
            Separator();
            Append(canonical);
            _separate = true;
        }

        /// <summary>Returns a copy of the document.</summary>
        public byte[] ToArray() => _buffer.WrittenSpan.ToArray();

        private void Open(byte token)
        {
            Separator();
            Append(token);
            _separate = false;
        }

        private void Close(byte token)
        {
            Append(token);
            _separate = true;
        }

        private void Separator()
        {
            if (_separate)
            {
                Append((byte)',');
            }
        }

        private void Append(byte value)
        {
            _buffer.GetSpan(1)[0] = value;
            _buffer.Advance(1);
        }

        private void Append(ReadOnlySpan<byte> value) => _buffer.Write(value);
    }
}
