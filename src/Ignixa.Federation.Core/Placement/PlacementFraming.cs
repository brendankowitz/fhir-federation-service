using System.Buffers.Binary;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Length-prefixed framing shared by the persisted placement encodings: each field is a big-endian <c>uint32</c> byte
/// count followed by the field bytes, so no concatenation of fields can alias another.
/// </summary>
internal static class PlacementFraming
{
    public static byte[] Frame(params ReadOnlySpan<byte[]> fields)
    {
        int length = 0;
        foreach (byte[] field in fields)
        {
            length += sizeof(uint) + field.Length;
        }

        byte[] bytes = new byte[length];
        int offset = 0;
        foreach (byte[] field in fields)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset), (uint)field.Length);
            offset += sizeof(uint);
            field.CopyTo(bytes, offset);
            offset += field.Length;
        }

        return bytes;
    }

    /// <summary>Reads fields framed by <see cref="Frame"/>; any read past the end, or bytes left at the end, is malformed.</summary>
    /// <param name="bytes">The framed bytes.</param>
    /// <param name="malformed">The one message of every failure; it names no byte or position.</param>
    internal ref struct FieldReader(ReadOnlySpan<byte> bytes, string malformed)
    {
        private ReadOnlySpan<byte> _rest = bytes;

        /// <summary>Reads the next field.</summary>
        public ReadOnlySpan<byte> Next()
        {
            if (_rest.Length < sizeof(uint))
            {
                throw new InvalidDataException(malformed);
            }

            uint length = BinaryPrimitives.ReadUInt32BigEndian(_rest);
            if (length > (uint)(_rest.Length - sizeof(uint)))
            {
                throw new InvalidDataException(malformed);
            }

            ReadOnlySpan<byte> field = _rest.Slice(sizeof(uint), (int)length);
            _rest = _rest[(sizeof(uint) + (int)length)..];
            return field;
        }

        /// <summary>Requires every byte to have been read.</summary>
        public readonly void End()
        {
            if (!_rest.IsEmpty)
            {
                throw new InvalidDataException(malformed);
            }
        }
    }
}
