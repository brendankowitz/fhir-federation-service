using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Specification.ValueSets.Normative;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>One coherent, immutable view of every registered shard's <see cref="ShardCapabilityEntry"/>.</summary>
/// <remarks>
/// A published snapshot never changes; the refresher publishes a new one instead. It belongs to the one registry its
/// refresher was created with, which <see cref="TryCreateSearchCapabilities"/> uses.
/// </remarks>
public sealed class ShardCapabilitySnapshot
{
    private static readonly ResourceType PatientType = ResourceType.Parse("Patient");

    // Deliberately empty, whatever the caller's proofs say: the narrow projection certifies nothing beyond ordinary search.
    private static readonly SearchCertification NoProof = new(new Dictionary<SearchParamType, IReadOnlyCollection<string>>(), [], [], [], []);

    private readonly ShardRegistry _registry;
    private readonly ImmutableDictionary<ShardId, ShardCapabilityEntry> _shards;
    private readonly IFederationSearchSpecification _specification;

    internal ShardCapabilitySnapshot(ShardRegistry registry, ImmutableDictionary<ShardId, ShardCapabilityEntry> shards, IFederationSearchSpecification specification)
    {
        _registry = registry;
        _shards = shards;
        _specification = specification;
    }

    /// <summary>Gets one entry for every shard in the registry, keyed by shard identifier.</summary>
    public IReadOnlyDictionary<ShardId, ShardCapabilityEntry> Shards => _shards;

    /// <summary>Gets whether every registered shard has supplied evidence. This does not indicate readiness or certification.</summary>
    public bool IsComplete => _shards.Values.All(entry => !entry.IsIncomplete);

    /// <summary>Gets whether any shard's latest fetch failed after it had previously supplied evidence.</summary>
    public bool IsDegraded => _shards.Values.Any(entry => entry.IsDegraded);

    /// <summary>
    /// Captures planner input for every shard of this snapshot's registry, pairing each shard's advertisement here with the
    /// caller's proof for exactly that descriptor and evidence instance.
    /// </summary>
    /// <param name="proofs">
    /// Materialized proofs, in any order. A proof binds by reference to a descriptor of this snapshot's registry and to the
    /// evidence instance this snapshot holds for that shard; others are ignored. The caller is accountable for each
    /// certification, which is never inferred from the advertisement, and an empty one is a legal, deliberate proof.
    /// </param>
    /// <param name="capabilities">
    /// The view over every registered shard, citing this snapshot's registry; <see langword="null"/> when there is none.
    /// It never changes, whatever the refresher publishes later.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when a shard has never supplied evidence, reports a version outside this view, or has no proof for its current evidence instance.
    /// Never a partial view. This does not indicate readiness. Evidence kept through a failed fetch is the same instance
    /// and keeps its proof; a successful refetch yields a new instance that needs a new proof even if it reads the same.
    /// </returns>
    /// <remarks>Synchronous and pure: it starts no fetch and runs no caller code.</remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="proofs"/> is default, holds <see langword="null"/>, or binds one descriptor and evidence pair twice
    /// (no order decides between them); or an advertisement the proofs match cannot become planner input
    /// (see <see cref="ShardCapabilityBridge.Create"/>).
    /// </exception>
    public bool TryCreateSearchCapabilities(ImmutableArray<ShardCapabilityProof> proofs, [NotNullWhen(true)] out SearchCapabilities? capabilities)
    {
        capabilities = null;
        if (!TryBindProofs(proofs, out List<ShardCapabilityProof>? bound))
        {
            return false;
        }

        capabilities = new SearchCapabilities(
            _registry,
            bound.Select(proof => ShardCapabilityBridge.Create(proof.Shard, proof.Evidence, proof.Certification)),
            _specification);
        return true;
    }

    /// <summary>
    /// Captures planner input for <c>Patient</c> alone and only the ordinary search parameters a trusted caller has measured.
    /// </summary>
    /// <param name="proofs">
    /// Materialized proofs bound exactly as for <see cref="TryCreateSearchCapabilities"/>. Only the binding is used: the
    /// optional modifiers, repetition, alternatives, exact counts and reference paths each proof certifies are ignored, and
    /// every shard is treated as if it had supplied an empty <see cref="SearchCertification"/>.
    /// </param>
    /// <param name="requiredParameterCodes">
    /// The mandatory Patient search codes, such as <c>_id</c> and <c>given</c>; compared ordinally, never case-folded, and
    /// each repeated code counts once. Every one must end up in the published Patient parameters.
    /// </param>
    /// <param name="capabilities">
    /// The view citing this snapshot's registry, over Patient alone with no includes or revincludes; <see langword="null"/>
    /// when there is none. It never changes, whatever the refresher publishes later.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when a shard has never supplied evidence, has no proof for its current evidence instance,
    /// advertises no searchable Patient, or when Core does not publish every required code: a code missing on any shard, or
    /// one whose declarations disagree with the selected release's meaning. Never a narrower, partially populated view. This does not
    /// indicate readiness.
    /// </returns>
    /// <remarks>
    /// <para>Synchronous and pure, like <see cref="TryCreateSearchCapabilities"/>. Every declaration of a required code, on
    /// the common list and on Patient, is kept in advertised order and duplicates are not merged, so Core resolves any
    /// disagreement.</para>
    /// <para>The registry is reused unchanged. <see cref="SearchCapabilities.SupportsLastUpdatedSort"/> is a registry
    /// profile fact, not an optional search certification; an unsorted-only caller must use profiles that do not
    /// certify stable <c>_lastUpdated</c> order across the registry.</para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="requiredParameterCodes"/> is default, empty, or contains a blank or <see langword="null"/> value.
    /// Also as for <see cref="TryCreateSearchCapabilities"/>, for the proofs and for a selected declaration the planner
    /// cannot represent.
    /// </exception>
    public bool TryCreatePatientSearchCapabilities(
        ImmutableArray<ShardCapabilityProof> proofs,
        ImmutableArray<string> requiredParameterCodes,
        [NotNullWhen(true)] out SearchCapabilities? capabilities)
    {
        capabilities = null;
        if (requiredParameterCodes.IsDefaultOrEmpty || requiredParameterCodes.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("The required Patient search codes are a non-empty array of search codes.", nameof(requiredParameterCodes));
        }

        if (!TryBindProofs(proofs, out _))
        {
            return false;
        }

        return TryProjectPatientSearchCapabilities(requiredParameterCodes, out capabilities);
    }

    // Projects this snapshot's evidence without saying anything about proof or readiness. Catalog admission must
    // validate that exact evidence and run its probes before releasing the resulting view.
    internal bool TryProjectPatientSearchCapabilities(
        ImmutableArray<string> requiredParameterCodes,
        [NotNullWhen(true)] out SearchCapabilities? capabilities) =>
        TryProject([new ProjectedResource(PatientType, requiredParameterCodes, [], [], [])], _ => NoProof, out capabilities);

    // The prototype catalog's reference view: only the selected resources, codes and include declarations, each shard under
    // its own bound proof. The caller is accountable for the proofs, which bind exactly as for TryCreateSearchCapabilities.
    internal bool TryProjectSearchCapabilities(
        ImmutableArray<ShardCapabilityProof> proofs,
        IReadOnlyList<ProjectedResource> selection,
        [NotNullWhen(true)] out SearchCapabilities? capabilities)
    {
        capabilities = null;
        if (!TryBindProofs(proofs, out List<ShardCapabilityProof>? bound))
        {
            return false;
        }

        Dictionary<ShardId, SearchCertification> certifications = bound.ToDictionary(proof => proof.Shard.Id, proof => proof.Certification);
        return TryProject(selection, shard => certifications[shard], out capabilities);
    }

    /// <summary>Gets the version of this snapshot's registry, which coverage attestations made from it must cite.</summary>
    internal string RegistryVersion => _registry.Version;

    /// <summary>Gets the registry this snapshot belongs to.</summary>
    internal ShardRegistry Registry => _registry;

    // Every shard must advertise every selected resource. Only the selected codes and include declarations it advertises are
    // kept, in advertised order (an include through ProjectedResource.KeptIncludes, which may keep a qualifying untyped
    // declaration as the typed one). Every published code must then be in Core's view; Core publishes no direct reference
    // filter, so a reference code is kept for planning without being required there.
    private bool TryProject(
        IReadOnlyList<ProjectedResource> selection,
        Func<ShardId, SearchCertification> certificationFor,
        [NotNullWhen(true)] out SearchCapabilities? capabilities)
    {
        capabilities = null;
        var shards = new List<ShardSearchCapability>(_registry.Shards.Count);
        foreach (ShardDescriptor shard in _registry.Shards)
        {
            if (_shards[shard.Id].Evidence is not { } evidence || !Accepts(evidence))
            {
                return false;
            }

            var resources = new List<ResourceSearchSupport>(selection.Count);
            foreach (ProjectedResource selected in selection)
            {
                if (!evidence.SearchableResources.TryGetValue(selected.Type, out ResourceSearchEvidence? resource))
                {
                    return false;
                }

                var codes = selected.PublishedCodes.Concat(selected.ReferenceCodes).ToHashSet(StringComparer.Ordinal);
                resources.Add(new ResourceSearchSupport(
                    selected.Type,
                    evidence.CommonSearchParameters.Concat(resource.SearchParameters)
                        .Where(parameter => codes.Contains(parameter.Code))
                        .Select(ShardCapabilityBridge.MapParameter),
                    selected.KeptIncludes(resource.Includes.Select(include => include.Value)),
                    resource.RevIncludes.Select(include => include.Value).Where(selected.RevIncludes.Contains)));
            }

            shards.Add(new ShardSearchCapability(shard.Id, resources, certificationFor(shard.Id), evidence.Version));
        }

        var view = new SearchCapabilities(_registry, shards, _specification);
        foreach (ProjectedResource selected in selection)
        {
            if (view.Resources.SingleOrDefault(resource => resource.Type == selected.Type) is not { } published
                || !selected.PublishedCodes.All(code => published.Parameters.Any(parameter => parameter.Code == code)))
            {
                return false;
            }
        }

        capabilities = view;
        return true;
    }

    // The one binding both projections share: argument checks, then one proof per shard for its current evidence instance.
    private bool TryBindProofs(ImmutableArray<ShardCapabilityProof> proofs, [NotNullWhen(true)] out List<ShardCapabilityProof>? bound)
    {
        bound = null;
        if (proofs.IsDefault || proofs.Any(proof => proof is null))
        {
            throw new ArgumentException("Proofs are a materialized array of proofs.", nameof(proofs));
        }

        // Reference equality: neither type overrides Equals.
        var seen = new HashSet<(ShardDescriptor, ShardCapabilityEvidence)>();
        if (!proofs.All(proof => seen.Add((proof.Shard, proof.Evidence))))
        {
            throw new ArgumentException("A shard descriptor and evidence pair has one proof.", nameof(proofs));
        }

        var matched = new List<ShardCapabilityProof>(_registry.Shards.Count);
        foreach (ShardDescriptor shard in _registry.Shards)
        {
            if (_shards[shard.Id].Evidence is not { } evidence
                || !Accepts(evidence)
                || proofs.SingleOrDefault(p => ReferenceEquals(p.Shard, shard) && ReferenceEquals(p.Evidence, evidence)) is not { } proof)
            {
                return false;
            }

            matched.Add(proof);
        }

        bound = matched;
        return true;
    }

    /// <summary>The descriptors of this snapshot's registry, in ordinal order.</summary>
    internal IReadOnlyList<ShardDescriptor> Descriptors => _registry.Shards;

    internal bool Accepts(ShardCapabilityEvidence evidence) =>
        _specification.AcceptedShardVersions.Any(version => string.Equals(version, evidence.Version, StringComparison.Ordinal));

    internal bool HasVersionMismatch =>
        _shards.Values.Any(entry => entry.Evidence is { } evidence && !Accepts(evidence));

    internal ShardCapabilitySnapshot With(ShardId shard, ShardCapabilityEntry entry) => new(_registry, _shards.SetItem(shard, entry), _specification);
}
