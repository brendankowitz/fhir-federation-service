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
}
