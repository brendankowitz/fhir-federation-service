using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A shard's lineage marker as the register holds it: the marker's exact identity, the sentinel its create-only write
/// uses, the nonce and canonical content digest from which a crash retry rebuilds and verifies the same marker, and
/// the lineage it records.
/// </summary>
/// <remarks>
/// <para>
/// The register holds one marker per generation, registered only at the shard's establishment or for
/// <see cref="LineageRecovery.To"/> after the generation advance in the shard's open recovery, and retires the previous
/// marker in the same log entry. Retired markers are kept forever, and a marker id is never reused. A marker is never
/// rewritten or repaired: an identical registration replays, and a different marker for the same lineage is refused.
/// </para>
/// <para>
/// The resource type and id are opaque to the contract: no resource type, profile or version rule is implied. The
/// content digest covers all permitted control content, excluding only explicitly allowed server-managed metadata.
/// Adoption of a marker found on the backend requires proof of exactly one matching historical version, never a version
/// identifier. Constructing a value proves nothing.
/// </para>
/// <para>
/// The canonical content is a deterministic function of this record (the marker's resource type and id, the lineage's
/// shard, token and generation, and the nonce) under the marker profile's codec, which adds only constants; the
/// digest excludes only the allowlisted server-managed metadata the backend adds. A retry rebuilds the content from
/// this record and writes it only if its digest equals <see cref="ContentDigest"/>; otherwise it refuses, writes
/// nothing and the shard stays closed. A profile whose content needs any other variable field is not a valid marker
/// profile under this contract.
/// </para>
/// </remarks>
public sealed record RegisteredMarker
{
    /// <summary>Creates a registered-marker value.</summary>
    /// <param name="marker">The marker's exact identity: a canonical control-marker id on the lineage's shard.</param>
    /// <param name="sentinel">The fresh sentinel the marker's create-only write uses; never itself written to a backend.</param>
    /// <param name="nonce">The marker's fresh nonce, part of its content.</param>
    /// <param name="contentDigest">The SHA-256 hex of the marker's canonical content.</param>
    /// <param name="lineage">The lineage the marker records.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The marker is not a canonical control-marker id or is on another shard, the nonce is empty, or the digest is not
    /// 64 lowercase hex characters.
    /// </exception>
    public RegisteredMarker(QualifiedIdentity marker, SentinelId sentinel, Guid nonce, string contentDigest, BackendLineage lineage)
    {
        ArgumentNullException.ThrowIfNull(marker);
        ArgumentNullException.ThrowIfNull(sentinel);
        ArgumentNullException.ThrowIfNull(lineage);
        if (!ControlMarkerId.TryParse(marker.Id.Value, out _) || marker.ShardAlias != lineage.Shard)
        {
            throw new ArgumentException("Expected a control marker on the lineage's shard.", nameof(marker));
        }

        Marker = marker;
        Sentinel = sentinel;
        Nonce = EvidenceGuard.Nonempty(nonce, nameof(nonce));
        ContentDigest = EvidenceGuard.Sha256Hex(contentDigest, nameof(contentDigest));
        Lineage = lineage;
    }

    /// <summary>Gets the marker's exact identity.</summary>
    public QualifiedIdentity Marker { get; }

    /// <summary>Gets the sentinel the marker's create-only write uses.</summary>
    public SentinelId Sentinel { get; }

    /// <summary>Gets the marker's fresh nonce.</summary>
    public Guid Nonce { get; }

    /// <summary>Gets the SHA-256 hex of the marker's canonical content.</summary>
    public string ContentDigest { get; }

    /// <summary>Gets the lineage the marker records.</summary>
    public BackendLineage Lineage { get; }
}
