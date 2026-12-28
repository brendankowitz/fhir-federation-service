using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The federation's genesis identity: what the configured trust anchor, held outside the recoverable stores, names. It
/// identifies the established genesis and the authorized register and evidence identities.
/// </summary>
/// <remarks>
/// <para>
/// All four parts are opaque and provider-neutral: no store type, account or mechanism is implied. Recovery verifies
/// the register's recorded genesis, and the evidence store's copy, against the configured anchor by equality, never
/// only against each other. The fresh <see cref="GenesisId"/> tells a second genesis from the first even when a
/// replacement store reuses every name.
/// </para>
/// <para>
/// First establishment requires independently authorized first-use evidence. Missing stores, mutually consistent empty
/// replacements or an inability to establish continuity never authorize a second genesis. Constructing a value proves
/// nothing.
/// </para>
/// </remarks>
public sealed record FederationGenesis
{
    /// <summary>Creates a genesis identity.</summary>
    /// <param name="genesisId">The genesis's fresh identifier.</param>
    /// <param name="federation">The configured federation identity.</param>
    /// <param name="registerIdentity">The opaque identity of the authorized lineage register.</param>
    /// <param name="evidenceIdentity">The opaque identity of the authorized evidence store.</param>
    /// <exception cref="ArgumentNullException">A string is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The id is empty or a string is empty or whitespace.</exception>
    public FederationGenesis(Guid genesisId, string federation, string registerIdentity, string evidenceIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(federation);
        ArgumentException.ThrowIfNullOrWhiteSpace(registerIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceIdentity);
        GenesisId = EvidenceGuard.Nonempty(genesisId, nameof(genesisId));
        Federation = federation;
        RegisterIdentity = registerIdentity;
        EvidenceIdentity = evidenceIdentity;
    }

    /// <summary>Gets the genesis's fresh identifier.</summary>
    public Guid GenesisId { get; }

    /// <summary>Gets the configured federation identity.</summary>
    public string Federation { get; }

    /// <summary>Gets the opaque identity of the authorized lineage register.</summary>
    public string RegisterIdentity { get; }

    /// <summary>Gets the opaque identity of the authorized evidence store.</summary>
    public string EvidenceIdentity { get; }
}
