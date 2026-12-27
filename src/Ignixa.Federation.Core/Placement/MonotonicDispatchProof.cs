using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// Unit-verified evidence that a dispatch applied, read from backend state that only its own success could produce
/// (docs/vnext/write-placement.md, Dispatch step 6). It settles an Unknown dispatch through
/// <see cref="DispatchState.Resolve(MonotonicDispatchProof, BackendLineage, WriteProfileManifest)"/>, and only under a
/// manifest that certifies <see cref="RequiredCapability"/> on the backend lineage the dispatch was authorized against.
/// </summary>
/// <remarks>
/// A monotonic proof carries no outcome: every variant that has a class proves Applied, and nothing proves that a
/// dispatch did not apply. The constructor is internal, so only the unit that verified the read builds one.
/// </remarks>
public abstract class MonotonicDispatchProof
{
    internal MonotonicDispatchProof(DispatchScope scope, BackendLineage lineage, string profilePin, string observationHash)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Lineage = lineage ?? throw new ArgumentNullException(nameof(lineage));
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePin);
        ProfilePin = profilePin;
        ObservationHash = EvidenceGuard.Sha256Hex(observationHash, nameof(observationHash));
    }

    /// <summary>Gets the exact dispatch the read attributes.</summary>
    internal DispatchScope Scope { get; }

    /// <summary>Gets the backend lineage the read was taken on.</summary>
    internal BackendLineage Lineage { get; }

    /// <summary>Gets the <see cref="WriteProfileManifest.Pin"/> of the build the read was interpreted under.</summary>
    internal string ProfilePin { get; }

    /// <summary>Gets the hash of the recorded read.</summary>
    internal string ObservationHash { get; }

    /// <summary>Gets the persisted tag of this proof's kind.</summary>
    internal abstract MonotonicVariant Variant { get; }

    /// <summary>Gets the capability the manifest must certify before this proof settles anything.</summary>
    internal abstract WriteCapability RequiredCapability { get; }

    /// <summary>
    /// Gets whether the proof settles the dispatch's whole sealed <paramref name="binding"/>: everything it names is
    /// bound, and every bound identity's effect is covered by what it proves.
    /// </summary>
    internal abstract bool IsWithin(AdmissionBinding binding);
}
