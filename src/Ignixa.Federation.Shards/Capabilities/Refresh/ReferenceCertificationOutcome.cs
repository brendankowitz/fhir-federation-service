using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>What the prototype catalog's reference-path certification concluded for one start snapshot.</summary>
/// <remarks>
/// The catalog treats them as three cases: <see cref="Certified"/> publishes the reference view, <see cref="NoCandidates"/>
/// and <see cref="IncompleteWitnesses"/> keep the Patient-only view, and <see cref="Refused"/> admits nothing, so a host
/// never serves part of a witness set that failed.
/// </remarks>
internal abstract record ReferenceCertificationOutcome
{
    private ReferenceCertificationOutcome()
    {
    }

    /// <summary>Every probe passed; <paramref name="Capabilities"/> is the very view the probes exercised.</summary>
    /// <param name="Capabilities">The reference view, bound to the start snapshot's registry and evidence.</param>
    /// <param name="Partners">Each shard's witness partner, so a later refusal of this view can name the pair.</param>
    internal sealed record Certified(SearchCapabilities Capabilities, IReadOnlyDictionary<ShardId, ShardDescriptor> Partners) : ReferenceCertificationOutcome;

    /// <summary>There is nothing to prove: the advertisement offers no reference search, or no Patient id is held by two owners.</summary>
    /// <param name="Reason">A fixed sentence for the log; it never carries a value read from a shard.</param>
    internal sealed record NoCandidates(string Reason) : ReferenceCertificationOutcome;

    /// <summary>
    /// Two owners share a Patient id, but the bounded inventory holds no complete witness set for them in both directions,
    /// so there is nothing to prove either: an incomplete set is absence of witnesses, not a failed probe.
    /// </summary>
    /// <param name="Owner">The owner whose witness set is incomplete.</param>
    /// <param name="Other">The other owner of the pair.</param>
    /// <param name="Missing">The kind of witness missing, a fixed name such as <c>own-absolute</c>; never a value.</param>
    internal sealed record IncompleteWitnesses(ShardDescriptor Owner, ShardDescriptor Other, string Missing) : ReferenceCertificationOutcome;

    /// <summary>Witness candidates exist and a step did not prove them.</summary>
    /// <param name="Probe">The step that refused.</param>
    /// <param name="Owner">The shard being probed.</param>
    /// <param name="Other">The other owner of the pair, when the step concerns one.</param>
    internal sealed record Refused(ReferenceProbe Probe, ShardDescriptor Owner, ShardDescriptor? Other) : ReferenceCertificationOutcome;
}
