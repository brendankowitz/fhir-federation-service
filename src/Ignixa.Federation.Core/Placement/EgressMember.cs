using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>Whether a gateway process is in the egress membership.</summary>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "A persisted state; zero is not a state and must be refused, not named.")]
public enum EgressMemberState
{
    /// <summary>The process joined and may hold egress; a fence waits for its acknowledgement or termination.</summary>
    Joined = 1,

    /// <summary>The process was removed on termination evidence and never rejoins.</summary>
    Removed = 2,
}

/// <summary>
/// One gateway process's row in the egress membership, the set a fence procedure snapshots and must hear from or see
/// terminated before any dispatch on its shards counts as drained.
/// </summary>
/// <remarks>
/// A record of membership, not evidence of liveness or termination. The termination hash is a reference to the
/// <see cref="TerminationEvidence"/> on which the member was removed; constructing a member proves nothing about that
/// evidence. The membership provider owns what this value cannot enforce: joins and removals happen under the exclusive
/// membership stage, and an incarnation is never added again once removed, so a removed member never rejoins.
/// <see cref="EgressMemberState.Joined"/> → <see cref="EgressMemberState.Removed"/> happens only after the
/// incarnation's <see cref="TerminationEvidence"/> has been verified, under the exclusive membership stage (M).
/// </remarks>
public sealed record EgressMember
{
    /// <summary>Creates a member value, for example one read back from the persisted membership row.</summary>
    /// <param name="incarnation">The process incarnation.</param>
    /// <param name="instanceId">The platform instance the process runs on, as the platform names it.</param>
    /// <param name="activationId">The activation the process dispatches under.</param>
    /// <param name="state">Whether the member is joined or removed.</param>
    /// <param name="terminationEvidenceHash">
    /// The content hash of the termination evidence the member was removed on; <see langword="null"/> exactly when
    /// <paramref name="state"/> is <see cref="EgressMemberState.Joined"/>.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="incarnation"/> or <paramref name="instanceId"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="state"/> is not a defined state.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="instanceId"/> is blank, <paramref name="activationId"/> is empty, or the termination hash is
    /// missing for a removed member, present for a joined one, or not a SHA-256 content hash.
    /// </exception>
    public EgressMember(
        ProcessIncarnation incarnation,
        string instanceId,
        Guid activationId,
        EgressMemberState state,
        string? terminationEvidenceHash)
    {
        ArgumentNullException.ThrowIfNull(incarnation);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        if ((state == EgressMemberState.Removed) != (terminationEvidenceHash is not null))
        {
            throw new ArgumentException(
                "Expected a termination evidence hash exactly when the member is removed.", nameof(terminationEvidenceHash));
        }

        Incarnation = incarnation;
        InstanceId = instanceId;
        ActivationId = EvidenceGuard.Nonempty(activationId, nameof(activationId));
        State = state;
        TerminationEvidenceHash = terminationEvidenceHash is null
            ? null
            : EvidenceGuard.Sha256Hex(terminationEvidenceHash, nameof(terminationEvidenceHash));
    }

    /// <summary>Gets the process incarnation, the member's identity.</summary>
    public ProcessIncarnation Incarnation { get; }

    /// <summary>Gets the platform instance the process runs on, as the platform names it.</summary>
    public string InstanceId { get; }

    /// <summary>Gets the activation the process dispatches under.</summary>
    public Guid ActivationId { get; }

    /// <summary>Gets whether the member is joined or removed.</summary>
    public EgressMemberState State { get; }

    /// <summary>
    /// Gets the content hash of the termination evidence the member was removed on; <see langword="null"/> while joined.
    /// </summary>
    public string? TerminationEvidenceHash { get; }
}
