using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// The continuation key ring can't protect or redeem links right now (design §7.4.1): the ring check found no usable key,
/// or Data Protection still serves a key the ring or its revocation record revokes. The caller retries later (503
/// <c>transient</c>); a link under a revoked key is a plain <see cref="CryptographicException"/> instead (400). It derives
/// from <see cref="CryptographicException"/> so any other consumer of Data Protection treats it as the failure it
/// already expects. Deliberately carries no message detail or inner exception.
/// </summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors",
    Justification = "Only the payload-free form may exist; a message or inner exception could carry key or token detail.")]
internal sealed class ContinuationKeysUnavailableException : CryptographicException
{
    /// <summary>Initializes a new instance of the <see cref="ContinuationKeysUnavailableException"/> class.</summary>
    public ContinuationKeysUnavailableException()
        : base("The continuation key ring has no usable key right now.")
    {
    }
}
