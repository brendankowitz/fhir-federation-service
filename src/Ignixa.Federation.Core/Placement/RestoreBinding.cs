using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// The register's durable record that a recovery bound a backend-changing operation: the shard, the recovery, the
/// operation and the register position of the binding.
/// </summary>
/// <remarks>
/// A binding is separate from the six recovery steps, and a recovery binds at most one operation, only at
/// <see cref="LineageRecoveryStep.Excluded"/> in the shard's unsuperseded recovery and before the operation executes.
/// <see cref="LineageRecoveryStep.GenerationAdvanced"/> then requires authenticated completion of this bound
/// operation. A binding read from the register is a receipt, never permission. Constructing a value proves nothing.
/// </remarks>
public sealed record RestoreBinding
{
    /// <summary>Creates a binding value.</summary>
    /// <param name="shard">The shard.</param>
    /// <param name="recoveryId">The binding recovery's id.</param>
    /// <param name="operation">The bound operation.</param>
    /// <param name="position">The register position of the binding.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The recovery id is empty, or the position precedes any possible binding: a recovery reaches
    /// <see cref="LineageRecoveryStep.Excluded"/> no earlier than two entries after establishment.
    /// </exception>
    public RestoreBinding(ShardAlias shard, Guid recoveryId, RestoreOperation operation, RegisterPosition position)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(position);
        if (position.Sequence <= (long)LineageRecoveryStep.Excluded + 1)
        {
            throw new ArgumentException("A binding follows establishment, closure and exclusion.", nameof(position));
        }

        Shard = shard;
        RecoveryId = EvidenceGuard.Nonempty(recoveryId, nameof(recoveryId));
        Operation = operation;
        Position = position;
    }

    /// <summary>Gets the shard.</summary>
    public ShardAlias Shard { get; }

    /// <summary>Gets the binding recovery's id.</summary>
    public Guid RecoveryId { get; }

    /// <summary>Gets the bound operation.</summary>
    public RestoreOperation Operation { get; }

    /// <summary>Gets the register position of the binding.</summary>
    public RegisterPosition Position { get; }
}
