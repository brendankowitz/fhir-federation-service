using System.Collections.Immutable;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// What <see cref="PrototypeBackendCatalog.TryAdmitAsync"/> admitted: the narrow search view and the resource types a host
/// may read, bound to the exact evidence the probes passed against.
/// </summary>
/// <remarks>
/// <para>Immutable. Admission is a local, opt-in prototype: the operator's choice of pinned profile attests the deployed
/// backend, and nothing here is a release certificate or an authorization. <see cref="ReadableResourceTypes"/> is a result
/// for the host to apply, not a restriction on the transport's own read.</para>
/// <para>It never changes after it is returned; <see cref="IsCurrent"/> says whether it still describes what the refresher
/// publishes.</para>
/// </remarks>
public sealed class PrototypeBackendAdmission
{
    private readonly ShardCapabilityRefresher _refresher;
    private readonly ImmutableArray<(ShardId Shard, ShardCapabilityEvidence Evidence)> _admitted;
    private readonly IReadOnlyDictionary<ShardId, ShardDescriptor>? _witnessPartners;

    internal PrototypeBackendAdmission(
        ShardCapabilityRefresher refresher,
        ImmutableArray<(ShardId Shard, ShardCapabilityEvidence Evidence)> admitted,
        SearchCapabilities searchCapabilities,
        ImmutableArray<ResourceType> readableResourceTypes,
        IReadOnlyDictionary<ShardId, ShardDescriptor>? witnessPartners)
    {
        _refresher = refresher;
        _admitted = admitted;
        _witnessPartners = witnessPartners;
        SearchCapabilities = searchCapabilities;
        ReadableResourceTypes = readableResourceTypes;
    }

    /// <summary>
    /// Gets the planner input. Always <c>Patient</c> with only <c>_id</c>, <c>given</c> and <c>name</c>. Only when live witnesses
    /// certified it, also <c>Observation</c> with single-value <c>_id</c> and <c>code</c> and the <c>subject</c> reference
    /// paths to <c>Patient</c> that it certifies (revinclude and the distributed forward chain) with OR alternatives on
    /// reference parameters only; never a token OR list, include extraction, distributed reverse chain, exact count,
    /// modifier or repetition. Its registry is the refresher's.
    /// </summary>
    public SearchCapabilities SearchCapabilities { get; }

    /// <summary>
    /// Gets the resource types every shard advertised an unmodified <c>read</c> for and the admission covers: <c>Patient</c>,
    /// and <c>Observation</c> only with the witnessed reference view.
    /// </summary>
    public ImmutableArray<ResourceType> ReadableResourceTypes { get; }

    /// <summary>
    /// Reports whether the refresher still publishes, for every shard, the very evidence instances this admission was
    /// granted against. Sends nothing.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> once any shard's evidence has been replaced, even by a successful refetch with identical
    /// content, which needs a new admission. A failed refresh keeps the evidence, so this stays <see langword="true"/>.
    /// </returns>
    public bool IsCurrent() => IsCurrentIn(_refresher.Current);

    /// <summary>
    /// Runs <paramref name="install"/> once, only if this admission is still current, with no refresh publication able to
    /// interleave between that check and the end of the action.
    /// </summary>
    /// <param name="install">
    /// Swaps already prepared state in. It runs on the calling thread while refresh publication waits, so it must be a short,
    /// nonblocking, synchronous swap of state built beforehand: no probes, network or other I/O, view construction, request
    /// work, or awaiting. It must not re-enter this admission or the refresher, or wait for a refresh to publish: a refresh
    /// cannot publish until the action returns. The caller trusts it; nothing here rolls back what it did.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if the action ran to completion. <see langword="false"/> if the evidence had already been
    /// replaced, in which case the action never runs. Evidence retained through a failed refresh stays eligible.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="install"/> is <see langword="null"/>.</exception>
    /// <exception cref="Exception">Whatever <paramref name="install"/> throws propagates unchanged; later refreshes and commits proceed.</exception>
    /// <remarks>
    /// Currency can change as soon as this returns: what holds is that no publication landed between the check and the
    /// action, not that the installed state stays current. <see cref="IsCurrent"/> remains a lock-free observation that
    /// guarantees nothing about what follows it. When a witnessed reference view is declined, the shard whose evidence was
    /// replaced is logged as a warning, by id and alias only, after the publication lock is released; when several were
    /// replaced, the first by shard id, whatever the registry's order.
    /// </remarks>
    public bool TryCommitIfCurrent(Action install)
    {
        ArgumentNullException.ThrowIfNull(install);
        if (_refresher.TryCommitIfCurrent(IsCurrentIn, install))
        {
            return true;
        }

        ShardCapabilitySnapshot now = _refresher.Current;
        if (_witnessPartners is { } partners
            && _admitted
                .OrderBy(admitted => admitted.Shard.Value, StringComparer.Ordinal)
                .FirstOrDefault(admitted => !ReferenceEquals(now.Shards[admitted.Shard].Evidence, admitted.Evidence)) is { Shard: { } stale })
        {
            PrototypeBackendCatalog.LogRefusal(
                _refresher.AdmissionLog,
                new ReferenceCertificationOutcome.Refused(
                    ReferenceProbe.EvidenceReplaced, now.Descriptors.Single(d => d.Id == stale), partners.GetValueOrDefault(stale)));
        }

        return false;
    }

    private bool IsCurrentIn(ShardCapabilitySnapshot snapshot) =>
        _admitted.All(admitted => ReferenceEquals(snapshot.Shards[admitted.Shard].Evidence, admitted.Evidence));
}
