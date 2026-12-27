using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>The hosting platform whose post-action read verified a process's termination.</summary>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "A persisted platform; zero is not a platform and must be refused, not named.")]
public enum TerminationPlatform
{
    /// <summary>The kubelet of a Ready node reported the exact container terminated.</summary>
    AksContainer = 1,

    /// <summary>After operator-approved deallocation, the instance read back deallocated or deleted.</summary>
    VmssInstance = 2,
}

/// <summary>
/// A reference to platform evidence that an egress member's process is terminated, for a member that cannot
/// acknowledge a fence.
/// </summary>
/// <remarks>
/// A reference to a durable record, not evidence of termination: constructing one proves nothing until
/// <see cref="IDispatchFence.VerifyAsync"/> reverifies the record behind <see cref="ContentHash"/>. The record holds a
/// verified post-action platform read for the exact container or instance. Lease or heartbeat expiry, pod deletion,
/// force deletion, a NotReady taint, a hibernated instance and a successful deallocation request never count as
/// termination. A VMSS deallocation needs an explicit operator approval for the exact instance and incarnation;
/// automation may prepare and verify it but never execute it.
/// </remarks>
public sealed record TerminationEvidence
{
    /// <summary>Creates a termination-evidence value, for example one read back from the durable record.</summary>
    /// <param name="incarnation">The terminated member.</param>
    /// <param name="platform">The platform that verified the termination.</param>
    /// <param name="contentHash">The durable record's content hash.</param>
    /// <param name="operatorApprovalHash">
    /// The content hash of the operator's approval; required for <see cref="TerminationPlatform.VmssInstance"/>.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="incarnation"/> or <paramref name="contentHash"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="platform"/> is not a defined platform.</exception>
    /// <exception cref="ArgumentException">
    /// A hash is not a SHA-256 content hash, or a VMSS termination has no operator approval.
    /// </exception>
    public TerminationEvidence(
        ProcessIncarnation incarnation,
        TerminationPlatform platform,
        string contentHash,
        string? operatorApprovalHash)
    {
        ArgumentNullException.ThrowIfNull(incarnation);
        if (!Enum.IsDefined(platform))
        {
            throw new ArgumentOutOfRangeException(nameof(platform));
        }

        if (platform == TerminationPlatform.VmssInstance && operatorApprovalHash is null)
        {
            throw new ArgumentException("A VMSS termination requires an operator approval.", nameof(operatorApprovalHash));
        }

        Incarnation = incarnation;
        Platform = platform;
        ContentHash = EvidenceGuard.Sha256Hex(contentHash, nameof(contentHash));
        OperatorApprovalHash = operatorApprovalHash is null
            ? null
            : EvidenceGuard.Sha256Hex(operatorApprovalHash, nameof(operatorApprovalHash));
    }

    /// <summary>Gets the terminated member.</summary>
    public ProcessIncarnation Incarnation { get; }

    /// <summary>Gets the platform that verified the termination.</summary>
    public TerminationPlatform Platform { get; }

    /// <summary>Gets the durable record's content hash.</summary>
    public string ContentHash { get; }

    /// <summary>
    /// Gets the content hash of the operator's approval; always present for <see cref="TerminationPlatform.VmssInstance"/>.
    /// </summary>
    public string? OperatorApprovalHash { get; }
}
