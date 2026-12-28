using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Ignixa.Federation.Tests.PlacementSql;

/// <summary>The arguments of <c>[unit].[RekeyActivation]</c> (unit/0007); a null member is sent as a typed NULL.</summary>
internal sealed record RekeyArguments(
    Guid? TransitionId,
    Guid? RecoveryId,
    Guid? PredecessorActivationId,
    Guid? ActivationId,
    long? ExpectedGateVersion,
    string? ExpectedOldDatabaseName,
    string? DatabaseName,
    byte[]? AuthorizationDigest);

/// <summary>The arguments of <c>[unit].[RepinActivation]</c> (unit/0008); a null member is sent as a typed NULL.</summary>
internal sealed record RepinArguments(
    Guid? TransitionId,
    Guid? ActivationId,
    Guid? RecoveryId,
    long? ExpectedGateVersion,
    string? DatabaseName,
    byte[]? RegistryVersion,
    int? PolicyVersion,
    long? TopologyGeneration)
{
    /// <summary>The domain tag unit/0008 hashes first, as ASCII bytes.</summary>
    public const string Tag = "ignixa.activation.repin.v1";

    /// <summary>
    /// The EvidenceDigest unit/0008 records, computed independently of SQL Server: SHA-256 over the tag's ASCII bytes,
    /// the 32 registry bytes, the policy version as 4 big-endian bytes and the topology generation as 8 big-endian bytes.
    /// </summary>
    public byte[] Digest()
    {
        byte[] tag = Encoding.ASCII.GetBytes(Tag);
        byte[] registry = RegistryVersion ?? throw new InvalidOperationException("A digest needs the registry version.");
        var message = new byte[tag.Length + registry.Length + sizeof(int) + sizeof(long)];
        tag.CopyTo(message, 0);
        registry.CopyTo(message, tag.Length);
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(tag.Length + registry.Length), PolicyVersion ?? throw new InvalidOperationException("A digest needs the policy version."));
        BinaryPrimitives.WriteInt64BigEndian(message.AsSpan(tag.Length + registry.Length + sizeof(int)), TopologyGeneration ?? throw new InvalidOperationException("A digest needs the topology generation."));
        return SHA256.HashData(message);
    }
}

/// <summary>The arguments of <c>[unit].[RaiseSealKeyFloor]</c> (unit/0009); a null member is sent as a typed NULL.</summary>
internal sealed record FloorArguments(
    Guid? TransitionId,
    Guid? ActivationId,
    Guid? RecoveryId,
    long? ExpectedGateVersion,
    string? DatabaseName,
    int? SealKeyFloor)
{
    /// <summary>The domain tag unit/0009 hashes first, as ASCII bytes.</summary>
    public const string Tag = "ignixa.activation.raise-seal-key-floor.v1";

    /// <summary>
    /// The EvidenceDigest unit/0009 records, computed independently of SQL Server: SHA-256 over the tag's ASCII bytes and
    /// the floor as 4 big-endian bytes.
    /// </summary>
    public byte[] Digest()
    {
        byte[] tag = Encoding.ASCII.GetBytes(Tag);
        var message = new byte[tag.Length + sizeof(int)];
        tag.CopyTo(message, 0);
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(tag.Length), SealKeyFloor ?? throw new InvalidOperationException("A digest needs the floor."));
        return SHA256.HashData(message);
    }
}
