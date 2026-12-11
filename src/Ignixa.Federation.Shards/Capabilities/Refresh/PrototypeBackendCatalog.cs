using System.Collections.Immutable;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;
using Microsoft.Extensions.Logging;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The two backend builds the local prototype is willing to federate, and the admission that binds a deployment to them.
/// This is an opt-in prototype, not a design spec §9.2 release certificate.
/// </summary>
/// <remarks>
/// <para><b>Profiles.</b> Both are GET only, follow <c>next</c> links, honor <c>_count</c> up to one, and certify no
/// <c>_lastUpdated</c> order, modifier, repetition or exact count. Every admission covers Patient <c>_id</c>, <c>given</c>
/// and <c>name</c> search plus qualified Patient read. Only live witnesses add the <c>Observation.subject:Patient</c>
/// reference paths, Observation <c>_id</c> and <c>code</c> search, OR alternatives on token and reference parameters, and
/// qualified Observation read. There is no default: a shard uses one only when an operator names it.</para>
/// <para><b>Trust.</b> Naming a profile for a backend is the operator's attestation of what is deployed there. The
/// advertised software identity and any local build digest cannot attest a remote binary, so admission checks the
/// advertisement and the live behavior, nothing about the binary.</para>
/// </remarks>
public static class PrototypeBackendCatalog
{
    private static readonly ResourceType PatientType = ResourceType.Parse("Patient");
    private static readonly ResourceType ObservationType = ResourceType.Parse("Observation");

    private static readonly Action<ILogger, string, string, string, string, string, Exception?> LogRefused = LoggerMessage.Define<string, string, string, string, string>(
        LogLevel.Warning,
        new EventId(1, "ReferencePathsRefused"),
        "Prototype catalog admission refused; the host stays cold: the Observation.subject:Patient reference-path probe {Probe} failed on shard {Shard} ({Alias}) against shard {Other} ({OtherAlias}).");

    private static readonly Action<ILogger, string, Exception?> LogPatientOnly = LoggerMessage.Define<string>(
        LogLevel.Information,
        new EventId(2, "ReferencePathsNotCandidates"),
        "Prototype catalog admitted the Patient view without Observation reference paths: {Reason}.");

    private static readonly Action<ILogger, string, string, string, string, string, Exception?> LogIncomplete = LoggerMessage.Define<string, string, string, string, string>(
        LogLevel.Information,
        new EventId(3, "ReferenceWitnessesIncomplete"),
        "Prototype catalog admitted the Patient view without Observation reference paths: shard {Shard} ({Alias}) has no complete witness set against shard {Other} ({OtherAlias}); missing {Missing}.");

    private static readonly Pinned Ignixa = new(
        new BackendProfile("Ignixa-src-2f07ac88", SupportsPostSearch: false, MaxCount: 1, NextLinkRedemption.FollowGet, LastUpdatedOrder: null),
        SoftwareIdentityPolicy.Exact(
            "Ignixa FHIR Server",
            "0.6.83--no-branch-.22+Branch.-no-branch-.Sha.2f07ac88d655b3e8e87d41c39f6c2b4039b5a8d7.2f07ac88d655b3e8e87d41c39f6c2b4039b5a8d7"),
        CountDialect.CountZeroWithSummaryCount);

    private static readonly Pinned MicrosoftFhirServer = new(
        new BackendProfile("MicrosoftFhirServer-src-2a67597a", SupportsPostSearch: false, MaxCount: 1, NextLinkRedemption.FollowGet, LastUpdatedOrder: null),
        SoftwareIdentityPolicy.Exact("FHIR Server for Azure", "1.0.0"),
        CountDialect.CountZero);

    /// <summary>
    /// Gets the pinned profiles to pass to <see cref="ShardRegistry.Create"/>. Admission recognizes these exact instances,
    /// not profiles that are equal in value or share a name.
    /// </summary>
    public static ImmutableArray<BackendProfile> Profiles { get; } = [Ignixa.Profile, MicrosoftFhirServer.Profile];

    /// <summary>Gets the Patient search codes every admission publishes.</summary>
    internal static ImmutableArray<string> RequiredCodes { get; } = ["_id", "given", "name"];

    /// <summary>
    /// Admits the refresher's current registry as a prototype deployment, or refuses.
    /// </summary>
    /// <param name="router">The real transport, built over the same registry instance as <paramref name="refresher"/>.</param>
    /// <param name="refresher">Supplies each shard's advertisement; the probes prove exactly the evidence held when this call starts.</param>
    /// <param name="cancellationToken">Cancels the admission. Cancellation is thrown, never reported as a refusal.</param>
    /// <returns>
    /// <para>The admission, or <see langword="null"/> when any shard has no pinned profile or evidence transported for the
    /// router's exact descriptor, advertises another software identity, lacks searchable Patient with <c>read</c> or any of
    /// the three selected codes (<c>_id</c>, <c>given</c>, <c>name</c>), fails the strict or <c>_lastUpdated</c>-replay
    /// probe, or had its evidence replaced meanwhile.</para>
    /// <para>Past that Patient view, the <c>Observation.subject:Patient</c> reference paths are certified only from live
    /// witnesses. When every shard advertises the Observation reference search and the bounded inventory finds a complete
    /// witness set for every pair of owners, the witness probes must all pass or the result is <see langword="null"/>; the
    /// refusal is logged with the step and the owners, never a value. Without such a set (no advertised search, no shared
    /// Patient id, or an incomplete witness set) the admission is the Patient view alone, logged with the pair and the
    /// missing witness kind where there is one.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="router"/> is disposed.</exception>
    /// <remarks>
    /// <para>The Patient probes are those of <see cref="ShardCapabilityAdmission"/>, sent over the router's ordinary transport,
    /// one shard at a time, and they sample behavior only: sampling is not sort certification. No second metadata exchange
    /// is made. A failure other than a shard call failure, such as a credential provider's own bug, propagates unchanged.</para>
    /// <para>The reference certification emits only each owner's canonical absolute URL, own side and foreign alike, never
    /// a relative reference; it certifies OR alternatives for token and reference parameters and no exact count, modifier
    /// or repetition. Its own strict and replay probes run on Observation, and its include, revinclude, forward-chain and
    /// reverse-chain probes run the gateway's own Core components against the very view returned. A registry with link base
    /// aliases is refused once candidates exist.</para>
    /// </remarks>
    public static async Task<PrototypeBackendAdmission?> TryAdmitAsync(
        MultiShardHttpClient router,
        ShardCapabilityRefresher refresher,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(router);
        ArgumentNullException.ThrowIfNull(refresher);
        cancellationToken.ThrowIfCancellationRequested();

        ShardCapabilitySnapshot start = refresher.Current;
        var shards = new List<Admittable>(start.Descriptors.Count);
        foreach (ShardDescriptor descriptor in start.Descriptors)
        {
            if (Admittable.TryCreate(descriptor, router, start) is not { } shard)
            {
                return null;
            }

            shards.Add(shard);
        }

        // The projection is authoritative; asking it first only spares probes for a deployment it would refuse anyway.
        if (!start.TryProjectPatientSearchCapabilities(RequiredCodes, out SearchCapabilities? capabilities))
        {
            return null;
        }

        foreach (Admittable shard in shards)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(refresher.EvidenceFor(shard.Descriptor), shard.Evidence)
                || !await ShardCapabilityAdmission.RunProbesAsync(shard.Client, shard.Descriptor, PatientType, shard.Evidence, cancellationToken)
                    .ConfigureAwait(false))
            {
                return null;
            }
        }

        ImmutableArray<ResourceType> readable = [PatientType];
        ReferenceCertificationOutcome reference = await PrototypeReferenceCertification
            .RunAsync(router, start, CountDialects(start.Descriptors), refresher.AdmissionLog, cancellationToken)
            .ConfigureAwait(false);
        switch (reference)
        {
            case ReferenceCertificationOutcome.Certified certified:
                capabilities = certified.Capabilities;
                readable = [PatientType, ObservationType];
                break;
            case ReferenceCertificationOutcome.NoCandidates none:
                LogPatientOnly(refresher.AdmissionLog, none.Reason, null);
                break;
            case ReferenceCertificationOutcome.IncompleteWitnesses incomplete:
                LogIncomplete(
                    refresher.AdmissionLog,
                    incomplete.Owner.Id.Value,
                    incomplete.Owner.Alias.Value,
                    incomplete.Other.Id.Value,
                    incomplete.Other.Alias.Value,
                    incomplete.Missing,
                    null);
                break;
            case ReferenceCertificationOutcome.Refused refused:
                LogRefusal(refresher.AdmissionLog, refused);
                return null;
        }

        var admission = new PrototypeBackendAdmission(
            refresher,
            [.. shards.Select(s => (s.Descriptor.Id, s.Evidence))],
            capabilities,
            readable,
            witnessPartners: (reference as ReferenceCertificationOutcome.Certified)?.Partners);
        cancellationToken.ThrowIfCancellationRequested();
        if (admission.IsCurrent())
        {
            return admission;
        }

        if (reference is ReferenceCertificationOutcome.Certified { Partners: var partners }
            && shards.FirstOrDefault(s => !ReferenceEquals(refresher.EvidenceFor(s.Descriptor), s.Evidence)) is { } replaced)
        {
            LogRefusal(
                refresher.AdmissionLog,
                new ReferenceCertificationOutcome.Refused(ReferenceProbe.EvidenceReplaced, replaced.Descriptor, partners.GetValueOrDefault(replaced.Descriptor.Id)));
        }

        return null;
    }

    /// <summary>The count dialect each shard's pinned profile answers, for every shard of <paramref name="shards"/>.</summary>
    /// <exception cref="ArgumentException">A shard does not name one of <see cref="Profiles"/> by reference.</exception>
    internal static IReadOnlyDictionary<ShardId, CountDialect> CountDialects(IEnumerable<ShardDescriptor> shards) =>
        shards.ToDictionary(
            shard => shard.Id,
            shard => (PinnedFor(shard.Profile) ?? throw new ArgumentException("Every shard names a pinned prototype profile.", nameof(shards))).Dialect);

    private static Pinned? PinnedFor(BackendProfile profile) =>
        ReferenceEquals(profile, Ignixa.Profile) ? Ignixa
        : ReferenceEquals(profile, MicrosoftFhirServer.Profile) ? MicrosoftFhirServer
        : null;

    /// <summary>Logs a refused reference certification: the step and the owners, by id and alias, and nothing else.</summary>
    internal static void LogRefusal(ILogger logger, ReferenceCertificationOutcome.Refused refused) =>
        LogRefused(
            logger,
            refused.Probe.ToString(),
            refused.Owner.Id.Value,
            refused.Owner.Alias.Value,
            refused.Other?.Id.Value ?? "none",
            refused.Other?.Alias.Value ?? "none",
            null);

    private sealed record Pinned(BackendProfile Profile, SoftwareIdentityPolicy Identity, CountDialect Dialect);

    private sealed record Admittable(
        ShardDescriptor Descriptor,
        HttpShardClient Client,
        ShardCapabilityEvidence Evidence)
    {
        // Null unless this descriptor carries a pinned profile, has transported evidence, and advertises that
        // profile's software and an unmodified Patient read.
        internal static Admittable? TryCreate(ShardDescriptor descriptor, MultiShardHttpClient router, ShardCapabilitySnapshot snapshot)
        {
            Pinned? pinned = PinnedFor(descriptor.Profile);
            if (pinned is null
                || router.FindClient(descriptor) is not { } client
                || snapshot.Shards[descriptor.Id].Evidence is not { } evidence
                || !ReferenceEquals(evidence.TransportedFrom, descriptor)
                || pinned.Identity.Match(evidence) != SoftwareIdentityMatch.Matched
                || !evidence.SearchableResources.TryGetValue(PatientType, out ResourceSearchEvidence? patient)
                || !patient.AdvertisesRead)
            {
                return null;
            }

            return new Admittable(descriptor, client, evidence);
        }
    }
}
