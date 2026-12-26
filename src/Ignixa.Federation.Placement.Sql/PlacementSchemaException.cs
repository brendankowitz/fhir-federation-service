using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// <see cref="PlacementSchema"/> refused the database. <see cref="Kind"/> says why; the message names the set, script,
/// column or schema involved. The database is unchanged by the refused call.
/// </summary>
/// <remarks>
/// Messages never include the connection string. They are not retryable: each case needs an operator (deploy the
/// right binary, restore, grant, or change the database setting), never an automatic repair.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Every refusal carries a kind; there is no inner exception to wrap.")]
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

    /// <summary>Gets why the database was refused.</summary>
    public PlacementSchemaFailure Kind { get; }
}
