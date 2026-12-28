using Ignixa.Federation.Core.Evidence;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// A backend-changing operation as a recovery binds it: its unique id, its kind and the digest of its exact request.
/// </summary>
/// <remarks>
/// The executor must authenticate the binding's provenance and recheck current authorization before starting the
/// operation, and must start it only after the binding is durable. A target name derived from the operation id proves
/// nothing about when the operation ran. Constructing a value proves nothing.
/// </remarks>
public sealed record RestoreOperation
{
    /// <summary>Creates an operation value.</summary>
    /// <param name="operationId">The operation's unique id.</param>
    /// <param name="kind">The operation's kind.</param>
    /// <param name="requestDigest">The SHA-256 hex of the operation's canonical request.</param>
    /// <exception cref="ArgumentException">The id is empty or the digest is not 64 lowercase hex characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a defined kind.</exception>
    public RestoreOperation(Guid operationId, RestoreOperationKind kind, string requestDigest)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Expected a defined operation kind.");
        }

        OperationId = EvidenceGuard.Nonempty(operationId, nameof(operationId));
        Kind = kind;
        RequestDigest = EvidenceGuard.Sha256Hex(requestDigest, nameof(requestDigest));
    }

    /// <summary>Gets the operation's unique id.</summary>
    public Guid OperationId { get; }

    /// <summary>Gets the operation's kind.</summary>
    public RestoreOperationKind Kind { get; }

    /// <summary>Gets the SHA-256 hex of the operation's canonical request.</summary>
    public string RequestDigest { get; }
}
