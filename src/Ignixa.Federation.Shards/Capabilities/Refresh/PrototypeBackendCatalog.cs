using System.Collections.Immutable;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;
using Microsoft.Extensions.Logging;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The backend builds the local prototype is willing to federate, and the admission that binds a deployment to them: two
/// commits, each pinned both as built from source and as its published container image. The two builds of one commit
/// advertise different software versions, so each has its own pin; behaviour is certified by the same live probes either
/// way. This is an opt-in prototype, not a design spec §9.2 release certificate.
/// </summary>
/// <remarks>
/// <para><b>Profiles.</b> All are GET only, follow <c>next</c> links, honor <c>_count</c> up to one, and certify no
/// <c>_lastUpdated</c> order, modifier, repetition or exact count. Every admission covers Patient <c>_id</c>, <c>given</c>
/// and <c>name</c> search plus qualified Patient read. Only live witnesses add the <c>Observation.subject:Patient</c>
/// reference paths the catalog certifies (revinclude and the distributed forward chain), single-value Observation <c>_id</c>
/// and <c>code</c> search, OR alternatives on reference parameters, and qualified Observation read; and only further token
/// witnesses add token OR lists of up to three values, the typed include and the distributed reverse chain.
/// There is no default: a shard uses one only when an operator names it.</para>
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

    private static readonly Action<ILogger, string, string, string, string, string, Exception?> LogNoWitnesses = LoggerMessage.Define<string, string, string, string, string>(
        LogLevel.Information,
        new EventId(3, "ReferenceWitnessesAbsent"),
        "Prototype catalog admitted the Patient view without Observation reference paths: no witnesses (complete inventory); shard {Shard} ({Alias}) has no complete witness set against shard {Other} ({OtherAlias}); missing {Missing}.");

    private static readonly Action<ILogger, int, string, string, string, string, string, Exception?> LogNotWithinRowBound = LoggerMessage.Define<int, string, string, string, string, string>(
        LogLevel.Warning,
        new EventId(5, "ReferenceWitnessesNotWithinRowBound"),
        "Prototype catalog admitted the Patient view without Observation reference paths: no witness set within the inventory bound ({Rows} rows; truncated); shard {Shard} ({Alias}) against shard {Other} ({OtherAlias}); partial witnesses seen: {Partial}.");

    private static readonly Action<ILogger, string, string, string, string, string, Exception?> LogNotWithinBudget = LoggerMessage.Define<string, string, string, string, string>(
        LogLevel.Warning,
        new EventId(6, "ReferenceWitnessesNotWithinBudget"),
        "Prototype catalog admitted the Patient view without Observation reference paths: no witness set found before the probe budget ran out (truncated); shard {Shard} ({Alias}) against shard {Other} ({OtherAlias}); partial witnesses seen: {Partial}.");

    private static readonly Action<ILogger, string, Exception?> LogTokenNotCandidates = LoggerMessage.Define<string>(
        LogLevel.Information,
        new EventId(7, "TokenListsNotCandidates"),
        "Prototype catalog admitted the reference view without token OR lists, _include or _has: {Reason}.");

    private static readonly Action<ILogger, string, string, string, string, string, Exception?> LogTokenNoWitnesses = LoggerMessage.Define<string, string, string, string, string>(
        LogLevel.Information,
        new EventId(8, "TokenWitnessesAbsent"),
        "Prototype catalog admitted the reference view without token OR lists, _include or _has: no token-arity witnesses (complete inventory); shard {Shard} ({Alias}) has no complete token witness set against shard {Other} ({OtherAlias}); missing {Missing}.");

    private static readonly Action<ILogger, string, string, string, string, Exception?> LogTokenNotWithinBudget = LoggerMessage.Define<string, string, string, string>(
        LogLevel.Warning,
        new EventId(9, "TokenWitnessesNotWithinBudget"),
        "Prototype catalog admitted the reference view without token OR lists, _include or _has: no token witness set found before the probe budget ran out (truncated); shard {Shard} ({Alias}) against shard {Other} ({OtherAlias}).");

    private static readonly Action<ILogger, string, string, string, string, string, Exception?> LogTokenNotSelected = LoggerMessage.Define<string, string, string, string, string>(
        LogLevel.Warning,
        new EventId(10, "TokenWitnessesNotSelected"),
        "Prototype catalog admitted the reference view without token OR lists, _include or _has: no token witness found by bounded selection (the search reached its work bound; nothing is proven absent); shard {Shard} ({Alias}) against shard {Other} ({OtherAlias}); {Missing}.");

    // brendankowitz/ignixa-fhir at 2f07ac88, built from source in a detached checkout: the version its metadata reported in
    // the native prototype runs (the committed east capture).
    private static readonly Pinned Ignixa = new(
        new BackendProfile("Ignixa-src-2f07ac88", SupportsPostSearch: false, MaxCount: 1, NextLinkRedemption.FollowGet, LastUpdatedOrder: null),
        SoftwareIdentityPolicy.Exact(
            "Ignixa FHIR Server",
            "0.6.83--no-branch-.22+Branch.-no-branch-.Sha.2f07ac88d655b3e8e87d41c39f6c2b4039b5a8d7.2f07ac88d655b3e8e87d41c39f6c2b4039b5a8d7"),
        CountDialect.CountZeroWithSummaryCount);

    // microsoft/fhir-server release/5.2.84 (commit 2a67597a) built from source: the version its metadata reported in the
    // native prototype runs (the committed west capture).
    private static readonly Pinned MicrosoftFhirServer = new(
        new BackendProfile("MicrosoftFhirServer-src-2a67597a", SupportsPostSearch: false, MaxCount: 1, NextLinkRedemption.FollowGet, LastUpdatedOrder: null),
        SoftwareIdentityPolicy.Exact("FHIR Server for Azure", "1.0.0"),
        CountDialect.CountZero);

    // The same Ignixa commit as published: ghcr.io/brendankowitz/ignixa-fhir:main-2f07ac8 (image revision label 2f07ac88).
    // The version is the informational version built into the image's assemblies.
    private static readonly Pinned IgnixaImage = new(
        new BackendProfile("Ignixa-image-2f07ac88", SupportsPostSearch: false, MaxCount: 1, NextLinkRedemption.FollowGet, LastUpdatedOrder: null),
        SoftwareIdentityPolicy.Exact("Ignixa FHIR Server", "0.6.104+Branch.main.Sha.2f07ac88d655b3e8e87d41c39f6c2b4039b5a8d7"),
        CountDialect.CountZeroWithSummaryCount);

    // The same Microsoft release as published: mcr.microsoft.com/healthcareapis/r4-fhir-server:5.2.84, whose metadata the
    // backend contract job observed reporting this version.
    private static readonly Pinned MicrosoftFhirServerImage = new(
        new BackendProfile("MicrosoftFhirServer-image-5.2.84", SupportsPostSearch: false, MaxCount: 1, NextLinkRedemption.FollowGet, LastUpdatedOrder: null),
        SoftwareIdentityPolicy.Exact("FHIR Server for Azure", "5.2.84"),
        CountDialect.CountZero);

    private static readonly ImmutableArray<Pinned> AllPinned = [Ignixa, MicrosoftFhirServer, IgnixaImage, MicrosoftFhirServerImage];

    /// <summary>
    /// Gets the pinned profiles to pass to <see cref="ShardRegistry.Create(System.Collections.Generic.IEnumerable{Core.Configuration.ShardOptions}, System.Collections.Generic.IEnumerable{BackendProfile})"/>: the Ignixa and Microsoft source builds, then
    /// their published images. Admission recognizes these exact instances, not profiles that are equal in value or share a
    /// name.
    /// </summary>
    public static ImmutableArray<BackendProfile> Profiles { get; } = [.. AllPinned.Select(pinned => pinned.Profile)];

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
    /// refusal is logged with the step and the owners, never a value. Without such a set the admission is the Patient view
    /// alone: logged as information with the pair and the missing witness kind when inventories read to their end prove the
    /// witnesses absent (or no shard advertises the search), and as a warning naming the pair and the bound when the
    /// inventory reached its row bound or the probe budget first, since a truncated prefix proves nothing absent. A contract
    /// failure while reading the inventory, or evidence replaced meanwhile, is <see langword="null"/>.</para>
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="router"/> is disposed.</exception>
    /// <remarks>
    /// <para>The Patient probes are those of <see cref="ShardCapabilityAdmission"/>, sent over the router's ordinary transport,
    /// one shard at a time, and they sample behavior only: sampling is not sort certification. No second metadata exchange
    /// is made. A failure other than a shard call failure, such as a credential provider's own bug, propagates unchanged.</para>
    /// <para>The reference certification emits only each owner's canonical absolute URL, own side and foreign alike, never
    /// a relative reference. It certifies the revinclude and the distributed forward chain on
    /// <c>Observation.subject:Patient</c> and OR alternatives on reference parameters up to
    /// <see cref="ReferencePathTerms.MaxReferenceAlternatives"/> arms; then, when every shard declares the typed include or the
    /// untyped one that covers it (<see cref="ReferencePathTerms.QualifiesForTypedInclude"/>; only the typed one is published) and
    /// every owner holds complete token witnesses, token OR lists up to <see cref="ReferencePathTerms.MaxTokenAlternatives"/>
    /// arms, include extraction and the distributed reverse chain. Without those token witnesses the reference view is
    /// admitted and the reason logged as information when an exact search of the complete inventories proves them absent, or
    /// as a warning when the run's deadline or the search's work bound came first; a token, include or
    /// reverse-chain probe that fails once they are found is a refusal. No exact count, modifier or repetition is certified.
    /// Its own strict and replay probes run on Observation, and its lookup, forward-chain, include and reverse-chain probes run
    /// the gateway's own Core components against the very view returned. A registry with link base aliases is refused once
    /// candidates exist.</para>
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
            .RunAsync(router, start, refresher.AdmissionLog, refresher.TimeProvider, cancellationToken)
            .ConfigureAwait(false);
        switch (reference)
        {
            case ReferenceCertificationOutcome.Certified certified:
                capabilities = certified.Capabilities;
                readable = [PatientType, ObservationType];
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
            // Said only once the evidence is known current, so a host left cold never follows an "admitted" entry.
            LogPatientOnlyOutcome(refresher.AdmissionLog, reference);
            return admission;
        }

        // Evidence replaced while the run read or probed leaves the host cold whatever the run concluded, and says so.
        if (shards.OrderBy(s => s.Descriptor.Id.Value, StringComparer.Ordinal).FirstOrDefault(s => !ReferenceEquals(refresher.EvidenceFor(s.Descriptor), s.Evidence)) is { } replaced)
        {
            LogRefusal(
                refresher.AdmissionLog,
                new ReferenceCertificationOutcome.Refused(ReferenceProbe.EvidenceReplaced, replaced.Descriptor, PartnerOf(reference, replaced.Descriptor)));
        }

        return null;
    }

    // Why the run admitted a narrower view: the Patient view without reference paths, or the reference view without token lists.
    private static void LogPatientOnlyOutcome(ILogger logger, ReferenceCertificationOutcome reference)
    {
        switch (reference)
        {
            case ReferenceCertificationOutcome.NoCandidates none:
                LogPatientOnly(logger, none.Reason, null);
                break;
            case ReferenceCertificationOutcome.NoWitnesses absent:
                LogNoWitnesses(logger, absent.Owner.Id.Value, absent.Owner.Alias.Value, absent.Other.Id.Value, absent.Other.Alias.Value, absent.Missing, null);
                break;
            case ReferenceCertificationOutcome.NotWithinBound bound:
                LogBound(logger, bound);
                break;
            case ReferenceCertificationOutcome.Certified { Narrowed: ReferenceCertificationOutcome.NoCandidates none }:
                LogTokenNotCandidates(logger, none.Reason, null);
                break;
            case ReferenceCertificationOutcome.Certified { Narrowed: ReferenceCertificationOutcome.NoWitnesses absent }:
                LogTokenNoWitnesses(logger, absent.Owner.Id.Value, absent.Owner.Alias.Value, absent.Other.Id.Value, absent.Other.Alias.Value, absent.Missing, null);
                break;
            case ReferenceCertificationOutcome.Certified { Narrowed: ReferenceCertificationOutcome.NotWithinBound bound }:
                LogTokenNotWithinBudget(logger, bound.Owner.Id.Value, bound.Owner.Alias.Value, bound.Other.Id.Value, bound.Other.Alias.Value, null);
                break;
            case ReferenceCertificationOutcome.Certified { Narrowed: ReferenceCertificationOutcome.NotSelected bounded }:
                LogTokenNotSelected(logger, bounded.Owner.Id.Value, bounded.Owner.Alias.Value, bounded.Other.Id.Value, bounded.Other.Alias.Value, bounded.Missing, null);
                break;
        }
    }
    // The owner a refusal about shard names beside it: its witness partner, or the other owner of the pair the run reported.
    private static ShardDescriptor? PartnerOf(ReferenceCertificationOutcome reference, ShardDescriptor shard) => reference switch
    {
        ReferenceCertificationOutcome.Certified certified => certified.Partners.GetValueOrDefault(shard.Id),
        ReferenceCertificationOutcome.NoWitnesses absent => absent.Owner == shard ? absent.Other : absent.Owner,
        ReferenceCertificationOutcome.NotWithinBound bound => bound.Owner == shard ? bound.Other : bound.Owner,
        _ => null,
    };

    // A truncated inventory is never reported as absence: the warning names the bound that cut the read and the pair.
    private static void LogBound(ILogger logger, ReferenceCertificationOutcome.NotWithinBound bound)
    {
        string partial = bound.PartialWitnesses ? "yes" : "no";
        if (bound.Bound == InventoryEnd.RowCap)
        {
            LogNotWithinRowBound(
                logger, ReferenceProbeBudget.MaxRowsPerSearch, bound.Owner.Id.Value, bound.Owner.Alias.Value, bound.Other.Id.Value, bound.Other.Alias.Value, partial, null);
        }
        else
        {
            LogNotWithinBudget(logger, bound.Owner.Id.Value, bound.Owner.Alias.Value, bound.Other.Id.Value, bound.Other.Alias.Value, partial, null);
        }
    }

    /// <summary>The count dialect each shard's pinned profile answers, for every shard of <paramref name="shards"/>.</summary>
    /// <exception cref="ArgumentException">A shard does not name one of <see cref="Profiles"/> by reference.</exception>
    internal static IReadOnlyDictionary<ShardId, CountDialect> CountDialects(IEnumerable<ShardDescriptor> shards) =>
        shards.ToDictionary(
            shard => shard.Id,
            shard => (PinnedFor(shard.Profile) ?? throw new ArgumentException("Every shard names a pinned prototype profile.", nameof(shards))).Dialect);

    private static Pinned? PinnedFor(BackendProfile profile) =>
        AllPinned.FirstOrDefault(pinned => ReferenceEquals(pinned.Profile, profile));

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
