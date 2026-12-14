using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>What the prototype catalog's reference-path certification concluded for one start snapshot.</summary>
/// <remarks>
/// The catalog treats them as three cases: <see cref="Certified"/> publishes its view (the full view, or the reference view
/// with <see cref="Certified.Narrowed"/> logged as why); <see cref="NoCandidates"/>,
/// <see cref="NoWitnesses"/> and <see cref="NotWithinBound"/> keep the Patient-only view, the last reported as a warning
/// because a bounded prefix proves nothing absent; and <see cref="Refused"/> admits nothing, so a host never serves part of
/// a witness set that failed.
/// </remarks>
internal abstract record ReferenceCertificationOutcome
{
    private ReferenceCertificationOutcome()
    {
    }

    /// <summary>
    /// Every probe passed; <paramref name="Capabilities"/> is the very view the probes exercised: the full view, with token OR
    /// lists, <c>_include</c> and <c>_has</c>, or, when <see cref="Narrowed"/> says why the token stage did not certify, the
    /// reference view without them.
    /// </summary>
    /// <param name="Capabilities">The view, bound to the start snapshot's registry and evidence.</param>
    /// <param name="Partners">Each shard's witness partner, so a later refusal of this view can name the pair.</param>
    internal sealed record Certified(SearchCapabilities Capabilities, IReadOnlyDictionary<ShardId, ShardDescriptor> Partners) : ReferenceCertificationOutcome
    {
        /// <summary>
        /// Gets why the token stage kept the reference view: <see cref="NoCandidates"/>, <see cref="NoWitnesses"/> or
        /// <see cref="NotWithinBound"/> or <see cref="NotSelected"/>, for the token witnesses; <see langword="null"/> when the full view is certified.
        /// </summary>
        public ReferenceCertificationOutcome? Narrowed { get; init; }
    }

    /// <summary>There is nothing to prove: some shard does not advertise the Observation reference search at all.</summary>
    /// <param name="Reason">A fixed sentence for the log; it never carries a value read from a shard.</param>
    internal sealed record NoCandidates(string Reason) : ReferenceCertificationOutcome;

    /// <summary>
    /// Inventories read to their end prove that a pair of owners has no complete witness set in both directions: the witnesses
    /// are absent, which is not a failed probe.
    /// </summary>
    /// <param name="Owner">The owner whose witness set is proven incomplete.</param>
    /// <param name="Other">The other owner of the pair.</param>
    /// <param name="Missing">The kind of witness missing, a fixed name such as <c>own-absolute</c>; never a value.</param>
    internal sealed record NoWitnesses(ShardDescriptor Owner, ShardDescriptor Other, string Missing) : ReferenceCertificationOutcome;

    /// <summary>
    /// No complete witness set was found within what the bounded inventory read, and nothing read proves one absent: a row
    /// bound or the run's budget cut an inventory short, and its unread rows might hold the witnesses.
    /// </summary>
    /// <param name="Owner">The owner of the pair whose inventory was cut short, when one of them was.</param>
    /// <param name="Other">The other owner of the pair.</param>
    /// <param name="Bound">What cut the read short: <see cref="InventoryEnd.RowCap"/> or <see cref="InventoryEnd.Budget"/>.</param>
    /// <param name="PartialWitnesses">Whether the prefixes held a shared Patient for the pair, so some witnesses were seen.</param>
    internal sealed record NotWithinBound(ShardDescriptor Owner, ShardDescriptor Other, InventoryEnd Bound, bool PartialWitnesses) : ReferenceCertificationOutcome;

    /// <summary>
    /// The token stage's exact witness search over a complete inventory reached its work bound
    /// (<see cref="TokenListRule.MaxSelectionWork"/>) before deciding: no token witness was found by bounded selection, and none
    /// is proven absent. Used only as <see cref="Certified.Narrowed"/>.
    /// </summary>
    /// <param name="Owner">The owner searched.</param>
    /// <param name="Other">Its witness partner.</param>
    /// <param name="Missing">The parameter's fixed label, such as <c>token-list Observation.code</c>; never a value.</param>
    internal sealed record NotSelected(ShardDescriptor Owner, ShardDescriptor Other, string Missing) : ReferenceCertificationOutcome;

    /// <summary>A complete witness set exists and a step did not prove it, or the inventory read broke its contract.</summary>
    /// <param name="Probe">The step that refused.</param>
    /// <param name="Owner">The shard being probed.</param>
    /// <param name="Other">The other owner of the pair, when the step concerns one.</param>
    internal sealed record Refused(ReferenceProbe Probe, ShardDescriptor Owner, ShardDescriptor? Other) : ReferenceCertificationOutcome;
}