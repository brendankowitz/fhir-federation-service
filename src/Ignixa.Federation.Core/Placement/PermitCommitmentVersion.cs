using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The version of a sealed <see cref="PermitCommitment"/>, persisted as <c>permitCommitmentVersion</c> beside its
/// digest. There is exactly one: no v1 frame exists, and any other value is refused.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1008:Enums should have zero value",
    Justification = "A persisted version byte with one valid value; zero is not a version and must be refused, not named.")]
[SuppressMessage(
    "Design",
    "CA1028:Enum storage should be Int32",
    Justification = "Persisted as the single permitCommitmentVersion byte beside the digest.")]
public enum PermitCommitmentVersion : byte
{
    /// <summary>
    /// The <c>Ignixa.Federation/permitCommitment/v2</c> frame over the whole <see cref="PermitBinding"/> and the
    /// holder nonce.
    /// </summary>
    V2 = 2,
}
