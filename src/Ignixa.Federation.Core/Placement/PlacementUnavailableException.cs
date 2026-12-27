using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The placement catalog could not give a trustworthy answer: the provider failed, persisted data is inconsistent, a
/// fence was lost, a commit outcome is unknown, or a trusted identity row is <see cref="IdentityState.Quarantined"/>
/// (no retry clears it, so never send <c>Retry-After</c>).
/// </summary>
/// <remarks>
/// <para>
/// Callers must fail the write before dispatch (503) and must never read this as "absent". After an unknown commit
/// outcome, nothing is dispatched; the caller re-reads its original ledger key before proceeding.
/// </para>
/// <para>
/// It is deliberately payload-free: it carries no message argument and no inner exception, because provider errors
/// can echo key values (a duplicate-key error quotes the key). Implementations log diagnostics through their own
/// redacted channel before throwing.
/// </para>
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Payload-free by design: a message or inner exception could carry raw placement keys from the provider.")]
public sealed class PlacementUnavailableException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PlacementUnavailableException"/> class.</summary>
    public PlacementUnavailableException()
        : base("The placement catalog is unavailable.")
    {
    }
}
