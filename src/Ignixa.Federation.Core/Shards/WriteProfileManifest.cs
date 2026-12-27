using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Shards;

/// <summary>
/// The write capabilities a pinned backend build declares, each with its <see cref="CapabilityStatus"/>
/// (docs/vnext/write-placement.md, Capability status). A capability that is undeclared, or only a candidate, decides
/// nothing.
/// </summary>
/// <remarks>
/// <para>
/// Every public path yields <see cref="CapabilityStatus.Candidate"/> only. A status is raised to
/// <see cref="CapabilityStatus.Certified"/> only through the internal <see cref="Certify"/>; the real certification
/// path is a later decision. The class is sealed and not a record, so no <see langword="with"/> expression can copy a
/// manifest with another status.
/// </para>
/// <para>
/// This is not yet wired into <see cref="BackendProfile"/> or the backend catalog; nothing selects a manifest for a
/// shard.
/// </para>
/// </remarks>
public sealed class WriteProfileManifest
{
    private readonly IReadOnlyDictionary<WriteCapability, CapabilityStatus> _statuses;

    private WriteProfileManifest(string pin, IReadOnlyDictionary<WriteCapability, CapabilityStatus> statuses)
    {
        Pin = pin;
        _statuses = statuses;
    }

    /// <summary>
    /// Gets the pinned Ignixa backend: <see cref="WriteCapability.MonotonicIfMatchUpdateApplied"/> as a candidate, and
    /// nothing else. <see cref="WriteCapability.Delete"/> is undeclared, so a delete success on it is indeterminate.
    /// </summary>
    /// <remarks>The pin <c>ignixa@2f07ac88</c> labels the catalog's pinned build; it is not matched against <c>/metadata</c>.</remarks>
    public static WriteProfileManifest IgnixaPinned { get; } =
        Declare("ignixa@2f07ac88", [WriteCapability.MonotonicIfMatchUpdateApplied]);

    /// <summary>
    /// Gets the pinned Microsoft FHIR Server build: no write capability at all. <see cref="WriteCapability.Delete"/> and
    /// <see cref="WriteCapability.BackendNoOpAttribution"/> are undeclared.
    /// </summary>
    /// <remarks>
    /// The pin <c>msfhir@2a67597a</c> is the source commit behind release 5.2.84. It labels the catalog's pinned build
    /// and is not matched against <c>/metadata</c>; the catalog recognizes that server by its own software name and
    /// version separately.
    /// </remarks>
    public static WriteProfileManifest MsFhir5284 { get; } = Declare("msfhir@2a67597a", []);

    /// <summary>Gets the label of the pinned backend build this manifest describes. Never blank.</summary>
    public string Pin { get; }

    /// <summary>Declares a manifest whose capabilities are all <see cref="CapabilityStatus.Candidate"/>.</summary>
    /// <param name="pin">The label of the pinned backend build. Not blank.</param>
    /// <param name="candidates">The declared capabilities; each defined and listed once. May be empty.</param>
    /// <returns>The manifest.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="pin"/> or <paramref name="candidates"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pin"/> is blank, or a capability is listed twice.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A capability is not a defined <see cref="WriteCapability"/>.</exception>
    public static WriteProfileManifest Declare(string pin, IEnumerable<WriteCapability> candidates)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);
        ArgumentNullException.ThrowIfNull(candidates);
        var statuses = new Dictionary<WriteCapability, CapabilityStatus>();
        foreach (WriteCapability capability in candidates)
        {
            if (!Enum.IsDefined(capability))
            {
                throw new ArgumentOutOfRangeException(nameof(candidates), "Each capability must be defined.");
            }

            if (!statuses.TryAdd(capability, CapabilityStatus.Candidate))
            {
                throw new ArgumentException("Each capability is declared once.", nameof(candidates));
            }
        }

        return new WriteProfileManifest(pin, statuses);
    }

    /// <summary>Gets the declared status of <paramref name="capability"/>.</summary>
    /// <param name="capability">The capability.</param>
    /// <returns>The status, or <see langword="null"/> when the manifest does not declare it.</returns>
    public CapabilityStatus? StatusOf(WriteCapability capability) =>
        _statuses.TryGetValue(capability, out CapabilityStatus status) ? status : null;

    /// <summary>Gets whether <paramref name="capability"/> is <see cref="CapabilityStatus.Certified"/>.</summary>
    /// <param name="capability">The capability.</param>
    /// <returns><see langword="true"/> only for a certified capability; never for a candidate or an undeclared one.</returns>
    public bool IsCertified(WriteCapability capability) => StatusOf(capability) == CapabilityStatus.Certified;

    /// <summary>
    /// Returns a copy with one declared capability raised to <see cref="CapabilityStatus.Certified"/>. Internal: only
    /// tests reach it until the certification path is decided. The evidence hash is checked so a certification always
    /// names its evidence; recording it belongs to that path.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="capability"/> is not declared, or <paramref name="certificationEvidenceHash"/> is not 64
    /// lowercase hex characters.
    /// </exception>
    internal WriteProfileManifest Certify(WriteCapability capability, string certificationEvidenceHash)
    {
        EvidenceGuard.Sha256Hex(certificationEvidenceHash, nameof(certificationEvidenceHash));
        if (!_statuses.ContainsKey(capability))
        {
            throw new ArgumentException("Only a declared capability can be certified.", nameof(capability));
        }

        return new WriteProfileManifest(Pin, new Dictionary<WriteCapability, CapabilityStatus>(_statuses)
        {
            [capability] = CapabilityStatus.Certified,
        });
    }
}
