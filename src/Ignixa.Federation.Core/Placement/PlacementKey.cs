using System.Buffers.Binary;
using System.Text;
using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The persisted identity of a placement: what an assignment is claimed for and what an identity record points at
/// (design §1). Compared by its canonical encoding.
/// </summary>
/// <remarks>
/// <para>
/// The encoding is a compatibility contract. The bytes are the length-prefixed fields <c>"IPK1"</c>, the kind
/// (<c>partition</c> or <c>resource</c>), the scope and, for a resource key, the type and id, each as a big-endian
/// <c>uint32</c> byte count followed by strict UTF-8. <see cref="Value"/> is those bytes as lowercase hex.
/// </para>
/// <para>
/// The bytes, wrapped by <c>PlacementFrame.Placement</c>, are the canonical framed identity given to
/// <see cref="IPlacementKeyProtector.ProtectLock"/> for the <see cref="PlacementLockClass.Placement"/> class. They are
/// reversible and guessable, so a store indexes a placement only by the keyed
/// <see cref="PlacementLockKey.Keyed"/> and never persists <see cref="Value"/> as an index or in evidence; recovery
/// carries the reversible key only inside authenticated encryption: the replay envelope, or a create claim's sealed
/// claim facts (#164).
/// </para>
/// <para>
/// A key can name a patient's resource, so <see cref="ToString"/> reveals only the kind.
/// </para>
/// </remarks>
public sealed record PlacementKey
{
    /// <summary>Encoded keys never exceed this many bytes; the largest valid key is 224 bytes.</summary>
    private const int MaxBytes = 256;

    private const string Magic = "IPK1";
    private const string PartitionLiteral = "partition";
    private const string ResourceLiteral = "resource";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private PlacementKey(PlacementKeyKind kind, PlacementScope scope, ResourceType? type, ResourceId? id)
    {
        Kind = kind;
        Scope = scope;
        Type = type;
        Id = id;
        Value = kind == PlacementKeyKind.Partition
            ? Encode(Magic, PartitionLiteral, scope.Value)
            : Encode(Magic, ResourceLiteral, scope.Value, type!.Value, id!.Value);
    }

    /// <summary>Gets the canonical encoding as lowercase hex.</summary>
    public string Value { get; }

    /// <summary>Gets what the key groups.</summary>
    public PlacementKeyKind Kind { get; }

    /// <summary>Gets the scope the key is drawn from.</summary>
    internal PlacementScope Scope { get; }

    /// <summary>Gets the resource type of a <see cref="PlacementKeyKind.Resource"/> key; otherwise null.</summary>
    internal ResourceType? Type { get; }

    /// <summary>Gets the resource id of a <see cref="PlacementKeyKind.Resource"/> key; otherwise null.</summary>
    internal ResourceId? Id { get; }

    /// <summary>Creates the key shared by every resource placed by partition in <paramref name="scope"/>.</summary>
    /// <param name="scope">The scope.</param>
    /// <returns>The partition key.</returns>
    public static PlacementKey CreatePartition(PlacementScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new PlacementKey(PlacementKeyKind.Partition, scope, type: null, id: null);
    }

    /// <summary>Creates the key of a single resource placed by its own identity.</summary>
    /// <param name="scope">The scope.</param>
    /// <param name="type">The resource type.</param>
    /// <param name="id">The resource id.</param>
    /// <returns>The resource key.</returns>
    public static PlacementKey CreateResource(PlacementScope scope, ResourceType type, ResourceId id)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(id);
        return new PlacementKey(PlacementKeyKind.Resource, scope, type, id);
    }

    /// <summary>Parses a key from its canonical lowercase hex encoding, as read back from a store.</summary>
    /// <param name="value">The canonical encoding.</param>
    /// <returns>The key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is not canonical lowercase hex of at most 256 bytes, or its framing, magic, kind, field
    /// count, UTF-8 or field values are invalid, or bytes trail the last field.
    /// </exception>
    public static PlacementKey Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0 || value.Length % 2 != 0 || value.Length > MaxBytes * 2 || !value.All(char.IsAsciiHexDigitLower))
        {
            throw Invalid("must be non-empty lowercase hex of at most 256 bytes.");
        }

        List<string> fields = ReadFields(Convert.FromHexString(value));
        if (fields.Count == 0 || fields[0] != Magic)
        {
            throw Invalid("unrecognised magic.");
        }

        PlacementScope? scope = null;
        bool valid = fields.Count switch
        {
            3 => fields[1] == PartitionLiteral && PlacementScope.TryParse(fields[2], out scope),
            5 => fields[1] == ResourceLiteral && PlacementScope.TryParse(fields[2], out scope),
            _ => false,
        };

        if (!valid)
        {
            throw Invalid("unrecognised kind, field count or scope.");
        }

        if (fields.Count == 3)
        {
            return CreatePartition(scope!);
        }

        return ResourceType.TryParse(fields[3], out ResourceType? type) && ResourceId.TryParse(fields[4], out ResourceId? id)
            ? CreateResource(scope!, type, id)
            : throw Invalid("invalid resource type or id.");
    }

    /// <summary>Returns a redacted description that reveals only the kind.</summary>
    /// <returns>A redacted description.</returns>
    public override string ToString() => $"PlacementKey {{ Kind = {Kind} }}";

    private static string Encode(params ReadOnlySpan<string> fields)
    {
        byte[][] encoded = new byte[fields.Length][];
        for (int i = 0; i < fields.Length; i++)
        {
            encoded[i] = StrictUtf8.GetBytes(fields[i]);
        }

        return Convert.ToHexStringLower(PlacementFraming.Frame(encoded));
    }

    private static List<string> ReadFields(ReadOnlySpan<byte> bytes)
    {
        var fields = new List<string>();
        while (!bytes.IsEmpty)
        {
            if (bytes.Length < sizeof(uint))
            {
                throw Invalid("truncated length prefix.");
            }

            uint length = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            bytes = bytes[sizeof(uint)..];
            if (length > (uint)bytes.Length)
            {
                throw Invalid("field extends past the end.");
            }

            try
            {
                fields.Add(StrictUtf8.GetString(bytes[..(int)length]));
            }
            catch (DecoderFallbackException)
            {
                throw Invalid("field is not valid UTF-8.");
            }

            bytes = bytes[(int)length..];
        }

        return fields;
    }

    private static ArgumentException Invalid(string reason) => new($"Invalid placement key: {reason}");
}
