using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// <see cref="PlacementSchema"/> refused the database. <see cref="Kind"/> says why; the message names the set, script,
/// column or schema involved. A refusal from <see cref="PlacementSchema.VerifyAsync(string, CancellationToken)"/> changes
/// nothing. One from <see cref="PlacementSchema.MigrateAsync(string, PlacementMigrationOptions, CancellationToken)"/> stops
/// the run; see that method for what may already be committed.
/// </summary>
/// <remarks>
/// Messages never include the connection string. A refusal is not automatically retryable. Each kind needs an operator
/// (deploy the right binary, restore, grant, change the database setting, or repair by hand), never an automatic repair,
/// except that after <see cref="PlacementSchemaFailure.LockLost"/> the operator may simply rerun.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Every refusal carries a kind; only the runner wraps a cause, through the internal constructor.")]
public sealed class PlacementSchemaException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PlacementSchemaException"/> class.</summary>
    /// <param name="kind">Why the database was refused.</param>
    /// <param name="message">What was found, naming the set, script, column or schema.</param>
    public PlacementSchemaException(PlacementSchemaFailure kind, string message)
        : base(message)
    {
        Kind = kind;
    }

    /// <summary>Initializes a new instance of the <see cref="PlacementSchemaException"/> class for a refusal the server reported.</summary>
    /// <param name="kind">Why the database was refused.</param>
    /// <param name="message">What was found, naming the set, script, column or schema.</param>
    /// <param name="innerException">The server's error that revealed it.</param>
    internal PlacementSchemaException(PlacementSchemaFailure kind, string message, Exception innerException)
        : base(message, innerException)
    {
        Kind = kind;
    }

    /// <summary>Gets why the database was refused.</summary>
    public PlacementSchemaFailure Kind { get; }
}
