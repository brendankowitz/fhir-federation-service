using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Execution.Includes;
using Ignixa.Federation.Core.Execution.References;
using Ignixa.Federation.Core.Execution.ReverseChains;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.Http;
using Ignixa.Specification.ValueSets.Normative;
using Microsoft.Extensions.Logging;
using static Ignixa.Federation.Shards.Capabilities.Refresh.ReferencePathTerms;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// Certifies <c>Observation.subject:Patient</c> for the prototype catalog from live witnesses: the include, revinclude,
/// distributed forward-chain and distributed reverse-chain operations, emitting only the owner's canonical absolute form,
/// own side and foreign alike, and never a relative reference.
/// </summary>
/// <remarks>
/// <para><b>Candidates.</b> A candidate exists only when the bounded inventory finds a complete witness set for every pair of
/// owners, in both directions (<see cref="ReferenceWitnessDiscovery"/>). Without an advertised reference search on every
/// shard the outcome is <see cref="ReferenceCertificationOutcome.NoCandidates"/>. When inventories read to their end prove
/// a pair has no complete set it is <see cref="ReferenceCertificationOutcome.NoWitnesses"/>; when no set is found within
/// what the row bound or the run's budget let it read, and nothing read proves one absent, it is
/// <see cref="ReferenceCertificationOutcome.NotWithinBound"/>, never reported as absence. All three keep the Patient view.
/// Whether the owners' common declarations project into a view that plans all four operations is decided only after
/// discovery: without complete witnesses it changes nothing, with complete ones a view that does not plan refuses. Once
/// every set is complete, every later step must pass (<see cref="ReferenceOperationVerification"/>), or the outcome is
/// <see cref="ReferenceCertificationOutcome.Refused"/>: an over-matching, missed, changed, truncated or budget-exhausted
/// verification is never a narrower success, and a complete set in a truncated inventory refuses because its expected
/// results cannot be derived. A malformed or undecodable inventory page, an oversized page, a repeated row or cursor, a
/// credential failure or any other failure that is not the run running out refuses too; it is neither absence nor a
/// bound.</para>
/// <para><b>Meaning.</b> Which Patient any stored reference names is decided by the gateway's own
/// <see cref="ReferenceClassifier"/> (<see cref="ReferenceInventory"/>); a spelling it cannot read, or a present literal
/// that is not a string, refuses rather than counting as a negative.</para>
/// <para><b>Bounds.</b> Every exchange is charged to the run's <see cref="ReferenceProbeBudget"/>: searches go through one
/// metered client (<see cref="ReferenceProbeClient"/>) that charges calls, bytes and rows, and the Observation strict and
/// replay probes run through the startup probes' metered entry points with that client's page observer;
/// the run has an elapsed ceiling, every continuation is charged, and a repeated cursor is a contract violation.
/// Cancellation by the caller propagates.</para>
/// <para><b>Privacy.</b> The only log written by a run is the measured lookup-form table, which names shards and fixed
/// labels; a refusal names its step and owners, never a value it sent or read.</para>
/// </remarks>
internal static class PrototypeReferenceCertification
{
    /// <summary>The resources and declarations the reference view keeps; anything else advertised is dropped.</summary>
    internal static ImmutableArray<ProjectedResource> Selection { get; } =
    [
        new(PatientType, PrototypeBackendCatalog.RequiredCodes, [], [], [RevInclude]),
        new(ObservationType, ["_id", "code"], ["subject"], [IncludeTyped, IncludeUntyped], []),
    ];

    /// <summary>Runs the certification against the evidence <paramref name="start"/> holds.</summary>
    /// <param name="router">The real transport over the start snapshot's registry.</param>
    /// <param name="start">The snapshot whose evidence the catalog already accepted for every shard.</param>
    /// <param name="dialects">Every shard's pinned count dialect, exactly as the host registers it.</param>
    /// <param name="log">Receives the measured lookup-form table, sanitized.</param>
    /// <param name="time">The clock the run's elapsed ceiling is measured on: the refresher's.</param>
    /// <param name="cancellationToken">The caller's token; its cancellation propagates.</param>
    /// <returns>The outcome; see <see cref="ReferenceCertificationOutcome"/>.</returns>
    internal static async Task<ReferenceCertificationOutcome> RunAsync(
        MultiShardHttpClient router,
        ShardCapabilitySnapshot start,
        IReadOnlyDictionary<ShardId, CountDialect> dialects,
        ILogger log,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (start.Descriptors.Count < 2 || !start.Descriptors.All(shard => AdvertisesReferenceSearch(start.Shards[shard.Id].Evidence!)))
        {
            return new ReferenceCertificationOutcome.NoCandidates("not every shard advertises the Observation reference search");
        }

        // A view that does not plan is not absence: whether it refuses depends on whether the witnesses are complete, which
        // only the inventories can tell. The owners it would name are those whose declarations conflict, when two do.
        SearchCapabilities? view = TryCreateView(start, out SearchCapabilities? planned) ? planned : null;
        (ShardDescriptor A, ShardDescriptor B)? conflict = view is null ? ConflictingIncludes(start) : null;

        // The deadline runs on the refresher's clock; the linked token also carries the caller's cancellation, which the
        // handlers below tell apart from the deadline by the caller's own token.
        using var deadline = new CancellationTokenSource(ReferenceProbeBudget.MaxElapsed, time);
        using var elapsed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        ReferenceProbeBudget budget = ReferenceProbeBudget.ForOneRun();
        var client = new ReferenceProbeClient(router.ForRequest(budget), budget, start.Registry);
        var inventory = new ReferenceInventory(start.Registry);
        var step = new ReferenceStep(InShardIdOrder(start.Descriptors)[0]);
        try
        {
            var discovery = new ReferenceWitnessDiscovery(start, client, inventory, step, cancellationToken, elapsed.Token);
            ReferenceWitnessSet witnesses;
            switch (await discovery.DiscoverAsync().ConfigureAwait(false))
            {
                case ReferenceWitnessDiscovery.Settled settled:
                    return settled.Outcome;
                case ReferenceWitnessDiscovery.Found found:
                    witnesses = found.Witnesses;
                    break;
                default:
                    throw new InvalidOperationException("Discovery returned neither a settled outcome nor witnesses.");
            }

            // Complete witnesses on owners whose common declarations cannot carry the four operations: a refusal, not absence,
            // naming the two owners that declare no include form in common, or the first witness pair when no two conflict.
            if (view is null)
            {
                (ShardDescriptor owner, ShardDescriptor other) = conflict ?? (witnesses.Pairs[0].A.Owner, witnesses.Pairs[0].B.Owner);
                step.Enter(ReferenceProbe.ViewPlanning, owner, other);
                return step.Refuse(ReferenceProbe.ViewPlanning);
            }

            if (discovery.RefuseUnusable(witnesses) is { } unusable)
            {
                return unusable;
            }

            return await new ReferenceOperationVerification(router, client, budget, start, view, inventory, dialects, log, step, elapsed.Token)
                .VerifyAsync(witnesses).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && ReferenceProbeBudget.IsExhaustion(exception, elapsed.Token))
        {
            return step.Refuse(ReferenceProbe.Budget);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsProbeFailure(exception))
        {
            return step.Refuse();
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static bool AdvertisesReferenceSearch(ShardCapabilityEvidence evidence) =>
        evidence.SearchableResources.TryGetValue(ObservationType, out ResourceSearchEvidence? observation)
        && observation.AdvertisesRead
        && Declares(evidence, observation, "subject", SearchParameterType.Reference)
        && Declares(evidence, observation, "code", SearchParameterType.Token)
        && Declares(evidence, observation, "_id", SearchParameterType.Token)
        && observation.Includes.Any(include => include.Value is IncludeTyped or IncludeUntyped)
        && evidence.SearchableResources.TryGetValue(PatientType, out ResourceSearchEvidence? patient)
        && patient.RevIncludes.Any(include => include.Value == RevInclude);

    private static bool Declares(ShardCapabilityEvidence evidence, ResourceSearchEvidence resource, string code, SearchParameterType type) =>
        evidence.CommonSearchParameters.Concat(resource.SearchParameters).Any(parameter => parameter.Code == code && parameter.Type == type);

    // The first two owners, in shard-id order, whose Observation include declarations share no certified form: the projection
    // keeps only forms every owner declares, so such a pair alone leaves the view without an include. Null when no two conflict.
    private static (ShardDescriptor A, ShardDescriptor B)? ConflictingIncludes(ShardCapabilitySnapshot start)
    {
        HashSet<string> FormsOf(ShardDescriptor shard) =>
        [
            .. start.Shards[shard.Id].Evidence!.SearchableResources[ObservationType].Includes
                .Select(include => include.Value)
                .Where(value => value is IncludeTyped or IncludeUntyped),
        ];

        IReadOnlyList<ShardDescriptor> shards = InShardIdOrder(start.Descriptors);
        for (int i = 0; i < shards.Count; i++)
        {
            ShardDescriptor a = shards[i];
            foreach (ShardDescriptor b in shards.Skip(i + 1))
            {
                if (!FormsOf(a).Overlaps(FormsOf(b)))
                {
                    return (a, b);
                }
            }
        }

        return null;
    }

    // The certification every shard is asked to earn, and the view it would publish: only if the reference paths plan on it.
    private static bool TryCreateView(ShardCapabilitySnapshot start, [NotNullWhen(true)] out SearchCapabilities? view)
    {
        var path = new ReferencePathCertification(
            new ReferencePath(ObservationType, "subject", PatientType),
            ReferencePathOperations.IncludeExtraction | ReferencePathOperations.RevIncludeSearch
                | ReferencePathOperations.DistributedForward | ReferencePathOperations.DistributedReverse,
            ReferenceSearchForms.CanonicalAbsolute,
            ReferenceSearchForms.CanonicalAbsolute,
            start.RegistryVersion,
            [Shape],
            Shape,
            MaxReferenceAlternatives);
        var certification = new SearchCertification(
            new Dictionary<SearchParamType, IReadOnlyCollection<string>>(),
            [],
            [SearchParamType.Token, SearchParamType.Reference],
            [],
            [path]);
        ImmutableArray<ShardCapabilityProof> proofs =
            [.. start.Descriptors.Select(shard => new ShardCapabilityProof(shard, start.Shards[shard.Id].Evidence!, certification))];
        if (!start.TryProjectSearchCapabilities(proofs, Selection, out view))
        {
            return false;
        }

        var planner = new SearchPlanner(view, new ChainResolutionOptions(), new LimitOptions());
        return TryPlan(planner, ObservationType, $"_include={IncludeTyped}") is not null
            && TryPlan(planner, PatientType, $"_revinclude={RevInclude}") is not null
            && TryPlan(planner, ObservationType, "subject:Patient.name=probe") is not null
            && TryPlan(planner, PatientType, "_has:Observation:subject:code=probe") is not null;
    }

    // Failures that say the witnesses were not proven, as opposed to defects, which propagate. A classified credential outage
    // is one: the inventories and lookups use the ordinary search exchange, which does not translate it as the startup
    // probes' exchange does. Any other provider exception is a defect.
    private static bool IsProbeFailure(Exception exception) => exception is ShardCallException or ShardFailureException
        or ShardCredentialException or RevIncludeCompilationException or ReverseChainRefusedException
        or ForwardIncludeRequestTooLargeException or TimeoutException or OperationCanceledException;
}
