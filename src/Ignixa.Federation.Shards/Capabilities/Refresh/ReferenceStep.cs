using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The step a reference certification run is in, so a failure thrown from inside it is reported against the right step and
/// owners. One per run; the run's steps are sequential.
/// </summary>
internal sealed class ReferenceStep(ShardDescriptor first)
{
    /// <summary>Gets the step in progress and the owners it concerns.</summary>
    public (ReferenceProbe Probe, ShardDescriptor Owner, ShardDescriptor? Other) Current { get; private set; } = (ReferenceProbe.Inventory, first, null);

    /// <summary>Starts a step.</summary>
    public void Enter(ReferenceProbe probe, ShardDescriptor owner, ShardDescriptor? other = null) => Current = (probe, owner, other);

    /// <summary>Refuses as <paramref name="probe"/>, against the owners of the step in progress.</summary>
    public ReferenceCertificationOutcome.Refused Refuse(ReferenceProbe probe) => new(probe, Current.Owner, Current.Other);

    /// <summary>Refuses the step in progress.</summary>
    public ReferenceCertificationOutcome.Refused Refuse() => Refuse(Current.Probe);
}
