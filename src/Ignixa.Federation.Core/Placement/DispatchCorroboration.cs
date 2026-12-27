using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The response content that a success status needs before <see cref="DispatchOutcomeClassifier"/> calls it Applied:
/// the <c>Location</c> of a create, the <c>ETag</c> of an update, or the per-entry outcomes of a whole transaction. A
/// status alone does not show that the create landed at the reserved identity, that the update wrote a new version, or
/// that every frozen entry succeeded.
/// </summary>
/// <remarks>
/// Each factory binds its input to the dispatch's sealed <see cref="AdmissionBinding"/>, checks the response content
/// once at construction, and keeps only the verdict and the exact <see cref="DispatchScope"/> it was built for, never
/// the identity or <c>Location</c> it checked. The scope is private; only <see cref="MatchesScope"/> compares it.
/// <see cref="DispatchOutcomeClassifier.Classify"/> answers indeterminate whenever a corroboration was built for any
/// other dispatch, so one dispatch's response content can never decide another's outcome.
/// </remarks>
internal sealed class DispatchCorroboration
{
    private const string HistorySegment = "/_history/";

    private readonly DispatchScope _scope;

    private DispatchCorroboration(
        DispatchScope scope,
        bool namesReservedIdentity = false,
        bool newVersionAttributed = false,
        bool everyFrozenEntryApplied = false,
        bool hasDeleteEntry = false)
    {
        _scope = scope;
        NamesReservedIdentity = namesReservedIdentity;
        NewVersionAttributed = newVersionAttributed;
        EveryFrozenEntryApplied = everyFrozenEntryApplied;
        HasDeleteEntry = hasDeleteEntry;
    }

    /// <summary>Corroborates a create response with the <c>Location</c> it returned.</summary>
    /// <param name="scope">The exact dispatch whose response this is; its admission is the binding's.</param>
    /// <param name="binding">The sealed admission binding of the dispatch.</param>
    /// <param name="reserved">The identity reserved for the create; one of the binding's identities.</param>
    /// <param name="registry">
    /// The registry that gives the reserved shard's canonical base, from which the exact expected full URL is built
    /// with <see cref="ShardRegistry.FullUrl"/>.
    /// </param>
    /// <param name="location">The response <c>Location</c>, or null when the response had none.</param>
    /// <returns>The corroboration.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="scope"/>, <paramref name="binding"/>, <paramref name="reserved"/> or
    /// <paramref name="registry"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="scope"/> belongs to another admission, <paramref name="reserved"/> is not one of the binding's
    /// identities or has no sentinel in <see cref="AdmissionBinding.Sentinels"/> (every create reserves one with its
    /// target), or its shard is not in <paramref name="registry"/>.
    /// </exception>
    internal static DispatchCorroboration Created(
        DispatchScope scope,
        AdmissionBinding binding,
        QualifiedIdentity reserved,
        ShardRegistry registry,
        string? location)
    {
        EnsureSameAdmission(scope, binding);
        ArgumentNullException.ThrowIfNull(reserved);
        ArgumentNullException.ThrowIfNull(registry);
        if (!binding.Identities.Contains(reserved))
        {
            throw new ArgumentException("The reserved identity is not part of the dispatch's admission binding.", nameof(reserved));
        }

        if (!binding.Sentinels.ContainsKey(reserved))
        {
            throw new ArgumentException("The create target has no sentinel in the dispatch's admission binding.", nameof(reserved));
        }

        return new(scope, namesReservedIdentity: IsLocationOf(FullUrlOf(reserved, registry), location));
    }

    /// <summary>Corroborates a conditional update response with the <c>ETag</c> it returned.</summary>
    /// <param name="scope">The exact dispatch whose response this is; its admission is the binding's.</param>
    /// <param name="binding">The sealed admission binding of the dispatch.</param>
    /// <param name="target">The updated identity; one of the binding's identities, with no sentinel.</param>
    /// <param name="expectedVersion">The version the update's <c>If-Match</c> named: a FHIR id, not an ETag.</param>
    /// <param name="etag">The response <c>ETag</c>, or null when the response had none.</param>
    /// <returns>The corroboration.</returns>
    /// <remarks>
    /// The opaque tag is compared as the version id, weak (<c>W/"2"</c>) or strong (<c>"2"</c>) alike: FHIR defines version
    /// ETags as weak, so a weak tag is the expected form, not a downgraded one.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="scope"/>, <paramref name="binding"/>, <paramref name="target"/> or
    /// <paramref name="expectedVersion"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="scope"/> belongs to another admission; <paramref name="target"/> is not one of the binding's
    /// identities or has a sentinel, which only a create target has; or <paramref name="expectedVersion"/> is not a FHIR
    /// id other than <c>.</c> or <c>..</c>.
    /// </exception>
    internal static DispatchCorroboration Updated(
        DispatchScope scope,
        AdmissionBinding binding,
        QualifiedIdentity target,
        string expectedVersion,
        string? etag)
    {
        EnsureSameAdmission(scope, binding);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(expectedVersion);
        if (!binding.Identities.Contains(target) || binding.Sentinels.ContainsKey(target))
        {
            throw new ArgumentException("The update target must be a bound identity without a sentinel.", nameof(target));
        }

        if (!ShardWriteLocation.IsId(expectedVersion))
        {
            throw new ArgumentException("The If-Match version must be a FHIR id.", nameof(expectedVersion));
        }

        return new(scope, newVersionAttributed: IsNewVersion(etag, expectedVersion));
    }

    /// <summary>Corroborates a transaction response with its raw per-entry outcomes.</summary>
    /// <param name="scope">The exact dispatch whose response this is; its admission is the binding's.</param>
    /// <param name="binding">The sealed admission binding of the dispatch.</param>
    /// <param name="registry">The registry that gives each create entry's expected full URL.</param>
    /// <param name="frozen">
    /// The frozen transaction entries in request order, each with its interaction, reserved identity and, for an update
    /// only, the version its <c>If-Match</c> named. Together they name every identity of <paramref name="binding"/>
    /// exactly once.
    /// </param>
    /// <param name="responses">
    /// The response entries in response order, which FHIR makes one-to-one with the request entries: each entry's
    /// parsed status, or null when it has none or it cannot be parsed, its <c>location</c> and its <c>etag</c>.
    /// </param>
    /// <returns>
    /// The corroboration. Every frozen entry is Applied only when the counts match and response <c>i</c> succeeds for
    /// frozen entry <c>i</c>: a create <c>201</c> at its reserved full URL, an update <c>200</c> whose <c>etag</c> names a
    /// version other than its <c>If-Match</c>, or a delete <c>200</c> or <c>204</c>. Any other entry status makes the
    /// whole transaction indeterminate. Whether a delete entry's success is attributable is the write profile's
    /// question, which <see cref="DispatchOutcomeClassifier.Classify"/> answers through <see cref="HasDeleteEntry"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="scope"/> belongs to another admission; <paramref name="frozen"/> is empty, repeats an identity,
    /// names one outside the binding, or misses one of the binding's identities; a create entry has no sentinel in
    /// <see cref="AdmissionBinding.Sentinels"/>, or an update or delete entry has one, so the frozen entries and the
    /// binding disagree; an update entry's expected version is not a FHIR id other than <c>.</c> or <c>..</c>, or another
    /// entry has one; or a create entry's shard is not in <paramref name="registry"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">A frozen entry's interaction is not create, update or delete.</exception>
    internal static DispatchCorroboration Entries(
        DispatchScope scope,
        AdmissionBinding binding,
        ShardRegistry registry,
        IReadOnlyList<(DispatchInteraction Interaction, QualifiedIdentity Reserved, string? ExpectedVersion)> frozen,
        IReadOnlyList<(int? Status, string? Location, string? ETag)> responses)
    {
        EnsureSameAdmission(scope, binding);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(frozen);
        ArgumentNullException.ThrowIfNull(responses);

        var named = new HashSet<QualifiedIdentity>();
        string?[] createUrls = new string?[frozen.Count];
        for (int i = 0; i < frozen.Count; i++)
        {
            (DispatchInteraction interaction, QualifiedIdentity reserved, string? expectedVersion) = frozen[i];
            if (interaction is not (DispatchInteraction.Create or DispatchInteraction.Update or DispatchInteraction.Delete))
            {
                throw new ArgumentOutOfRangeException(nameof(frozen), "A frozen entry must be a create, update or delete.");
            }

            if (reserved is null || !binding.Identities.Contains(reserved) || !named.Add(reserved))
            {
                throw new ArgumentException("Each frozen entry must name a distinct identity of the admission binding.", nameof(frozen));
            }

            // Every create reserves a sentinel with its target; nothing else has one. Since every sentinel is keyed by a
            // bound identity and the entries must name each identity once, this also accounts for every sentinel.
            if (binding.Sentinels.ContainsKey(reserved) != (interaction == DispatchInteraction.Create))
            {
                throw new ArgumentException("Each create entry, and only a create entry, must have a sentinel in the admission binding.", nameof(frozen));
            }

            // Only an update carries an If-Match version; it decides whether the entry's etag shows a new version.
            if (interaction == DispatchInteraction.Update
                ? expectedVersion is null || !ShardWriteLocation.IsId(expectedVersion)
                : expectedVersion is not null)
            {
                throw new ArgumentException("Each update entry, and only an update entry, carries its If-Match version as a FHIR id.", nameof(frozen));
            }

            createUrls[i] = interaction == DispatchInteraction.Create ? FullUrlOf(reserved, registry) : null;
        }

        if (named.Count == 0 || named.Count != binding.Identities.Count)
        {
            throw new ArgumentException("The frozen entries must name every identity of the admission binding.", nameof(frozen));
        }

        bool applied = responses.Count == frozen.Count;
        for (int i = 0; applied && i < frozen.Count; i++)
        {
            (int? status, string? location, string? etag) = responses[i];
            applied = (frozen[i].Interaction, status) switch
            {
                (DispatchInteraction.Create, 201) => IsLocationOf(createUrls[i]!, location),
                (DispatchInteraction.Update, 200) => IsNewVersion(etag, frozen[i].ExpectedVersion!),
                (DispatchInteraction.Delete, 200 or 204) => true,
                _ => false,
            };
        }

        bool hasDeleteEntry = frozen.Any(entry => entry.Interaction == DispatchInteraction.Delete);
        return new(scope, everyFrozenEntryApplied: applied, hasDeleteEntry: hasDeleteEntry);
    }

    /// <summary>Gets whether this corroboration was built for exactly <paramref name="scope"/>.</summary>
    /// <param name="scope">The dispatch being classified.</param>
    /// <returns><see langword="true"/> only for the exact scope the factory bound.</returns>
    internal bool MatchesScope(DispatchScope scope) => _scope == scope;

    /// <summary>
    /// Gets whether the create <c>Location</c> is the reserved resource's exact full URL, <c>{fullUrl}</c> or
    /// <c>{fullUrl}/_history/{vid}</c> with a <c>vid</c> that is a FHIR id other than <c>.</c> or <c>..</c>. It is never
    /// true when the reserved id is <c>.</c> or <c>..</c>, whose URL resolves to the parent.
    /// </summary>
    internal bool NamesReservedIdentity { get; }

    /// <summary>
    /// Gets whether the update's <c>ETag</c> is <c>W/"{vid}"</c> or <c>"{vid}"</c>, where <c>vid</c> is a FHIR id other
    /// than <c>.</c> or <c>..</c> and differs ordinally from the <c>If-Match</c> version: the backend reports writing a
    /// new version. A missing or malformed <c>ETag</c>, or one naming the <c>If-Match</c> version, is never attributable.
    /// </summary>
    internal bool NewVersionAttributed { get; }

    /// <summary>Gets whether every frozen transaction entry has its own success, in order and with a matching count.</summary>
    internal bool EveryFrozenEntryApplied { get; }

    /// <summary>Gets whether any frozen transaction entry is a delete, whose success only a certified profile attributes.</summary>
    internal bool HasDeleteEntry { get; }

    private static void EnsureSameAdmission(DispatchScope scope, AdmissionBinding binding)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(binding);
        if (scope.AdmissionId != binding.AdmissionId)
        {
            throw new ArgumentException("The dispatch scope belongs to another admission.", nameof(scope));
        }
    }

    // An ETag is an entity tag, strong or weak: "{vid}" or W/"{vid}", with "W/" in exactly that case. The version is
    // compared ordinally with the If-Match version; a version that is not a FHIR id, or "." or "..", fails closed.
    private static bool IsNewVersion(string? etag, string expectedVersion)
    {
        if (etag is null)
        {
            return false;
        }

        ReadOnlySpan<char> tag = etag.StartsWith("W/", StringComparison.Ordinal) ? etag.AsSpan(2) : etag.AsSpan();
        if (tag.Length < 2 || tag[0] != '"' || tag[^1] != '"')
        {
            return false;
        }

        string version = tag[1..^1].ToString();
        return ShardWriteLocation.IsId(version) && !string.Equals(version, expectedVersion, StringComparison.Ordinal);
    }

    private static string FullUrlOf(QualifiedIdentity reserved, ShardRegistry registry) =>
        registry.TryGetByAlias(reserved.ShardAlias, out ShardDescriptor? shard)
            ? registry.FullUrl(new ResourceKey(shard.Id, reserved.Type, reserved.Id))
            : throw new ArgumentException("The reserved identity's shard is not in the registry.", nameof(reserved));

    // Exact text comparison, not System.Uri, which normalizes "." and ".." segments, escapes and default ports.
    // Scheme and authority compare case-insensitively, the path ordinally. Anything else fails closed: a relative or
    // prefixed reference, a foreign base, user info, a port that differs from the canonical URL's (a port the canonical
    // URL carries must appear exactly; a default port it omits must stay omitted), a query or fragment, a trailing
    // slash, a "_history" in another case, or a version that is not a FHIR id. "." and ".." are valid FHIR ids, but a
    // URL ending in either resolves to the parent rather than the resource, so a reserved id of either, or such a
    // version, is refused here, as ShardWriteLocation refuses it, and the outcome stays indeterminate.
    private static bool IsLocationOf(string fullUrl, string? location)
    {
        if (string.IsNullOrEmpty(location)
            || location.AsSpan().IndexOfAny('?', '#') >= 0
            || !TrySplit(fullUrl, out string expectedOrigin, out string expectedPath)
            || !TrySplit(location, out string origin, out string path)
            || !string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase)
            || expectedPath.EndsWith("/.", StringComparison.Ordinal)
            || expectedPath.EndsWith("/..", StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(path, expectedPath, StringComparison.Ordinal))
        {
            return true;
        }

        string versioned = expectedPath + HistorySegment;
        return path.StartsWith(versioned, StringComparison.Ordinal) &&         ShardWriteLocation.IsId(path[versioned.Length..]);
    }

    // Splits "scheme://authority/path" into "scheme://authority" and "/path"; anything else is not absolute.
    private static bool TrySplit(string url, out string origin, out string path)
    {
        int scheme = url.IndexOf("://", StringComparison.Ordinal);
        int slash = scheme <= 0 ? -1 : url.IndexOf('/', scheme + 3, StringComparison.Ordinal);
        if (slash <= scheme + 3)
        {
            origin = path = string.Empty;
            return false;
        }

        origin = url[..slash];
        path = url[slash..];
        return true;
    }
}
