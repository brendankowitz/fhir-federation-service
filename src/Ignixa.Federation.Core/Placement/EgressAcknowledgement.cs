using System.Collections.ObjectModel;
using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// One egress member's acknowledgement of a fence on one shard: the epoch it actually installed there, with each
/// dispatch it had registered there below that epoch classified as not sent or possibly sent.
/// </summary>
/// <remarks>
/// A reference to a durable record, not evidence of drain: constructing one proves nothing until
/// <see cref="IDispatchFence.VerifyAsync"/> reverifies the record behind <see cref="ContentHash"/>. The member writes it
/// from its send registry under the registry lock, after waiting for every registered dispatch below the installed
/// epoch, so the lists together name every such dispatch. The installed epoch is read there and never decreases, so
/// an acknowledgement of a stale fence message names a newer epoch and never counts for the stale fence. That
/// completeness, reporting the epoch actually installed, and treating a socket error, timeout or cancellation as
/// possibly sent rather than not sent, are the member's obligations; this value checks only that the lists are
/// disjoint and free of duplicates.
/// </remarks>
public sealed record EgressAcknowledgement
{
    /// <summary>Creates an acknowledgement value, for example one read back from the durable record.</summary>
    /// <param name="fenceId">The fence procedure acknowledged.</param>
    /// <param name="incarnation">The acknowledging member.</param>
    /// <param name="installed">
    /// The epoch the member actually installed on the shard it acknowledges, read under its send-registry lock.
    /// </param>
    /// <param name="notSent">Dispatch IDs registered below the epoch that never reached transport handoff.</param>
    /// <param name="possiblySent">Dispatch IDs registered below the epoch that may have reached the backend.</param>
    /// <param name="contentHash">The durable record's content hash.</param>
    /// <exception cref="ArgumentNullException">A reference argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="fenceId"/> or a dispatch ID is empty, a list holds a dispatch ID twice, the lists share a dispatch
    /// ID, or <paramref name="contentHash"/> is not a SHA-256 content hash.
    /// </exception>
    public EgressAcknowledgement(
        Guid fenceId,
        ProcessIncarnation incarnation,
        DispatchEpoch installed,
        IReadOnlyList<Guid> notSent,
        IReadOnlyList<Guid> possiblySent,
        string contentHash)
    {
        ArgumentNullException.ThrowIfNull(incarnation);
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(notSent);
        ArgumentNullException.ThrowIfNull(possiblySent);
        FenceId = EvidenceGuard.Nonempty(fenceId, nameof(fenceId));
        Incarnation = incarnation;
        Installed = installed;
        NotSent = DistinctDispatches(notSent, nameof(notSent));
        PossiblySent = DistinctDispatches(possiblySent, nameof(possiblySent));
        if (NotSent.Intersect(PossiblySent).Any())
        {
            throw new ArgumentException("Expected no dispatch both not sent and possibly sent.", nameof(possiblySent));
        }

        ContentHash = EvidenceGuard.Sha256Hex(contentHash, nameof(contentHash));
    }

    /// <summary>Gets the fence procedure acknowledged.</summary>
    public Guid FenceId { get; }

    /// <summary>Gets the acknowledging member.</summary>
    public ProcessIncarnation Incarnation { get; }

    /// <summary>Gets the epoch the member installed; its shard is the shard acknowledged.</summary>
    public DispatchEpoch Installed { get; }

    /// <summary>Gets the dispatch IDs registered below the epoch that never reached transport handoff.</summary>
    public IReadOnlyList<Guid> NotSent { get; }

    /// <summary>Gets the dispatch IDs registered below the epoch that may have reached the backend.</summary>
    public IReadOnlyList<Guid> PossiblySent { get; }

    /// <summary>Gets the durable record's content hash.</summary>
    public string ContentHash { get; }

    private static ReadOnlyCollection<Guid> DistinctDispatches(IReadOnlyList<Guid> dispatches, string name)
    {
        Guid[] copy = [.. dispatches.Select(id => EvidenceGuard.Nonempty(id, name))];
        return copy.Distinct().Count() == copy.Length
            ? Array.AsReadOnly(copy)
            : throw new ArgumentException("Expected each dispatch once.", name);
    }
}
