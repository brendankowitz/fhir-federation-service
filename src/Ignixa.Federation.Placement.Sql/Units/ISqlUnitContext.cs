using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// What a provider sharing a placement unit borrows from it: the unit's open connection and its transaction, nothing
/// else. The catalog and the ledger run their statements here and never begin, commit or roll back the transaction,
/// take an application lock or dispose either object; the unit owns all of that.
/// </summary>
/// <remarks>
/// Reads after the unit's locks are taken must be latest-committed: the database runs READ_COMMITTED_SNAPSHOT, so a
/// provider reads with <c>WITH (READCOMMITTEDLOCK)</c> rather than from the row-version store. Both properties throw
/// <see cref="InvalidOperationException"/> once the unit is committing, committed, doomed or disposed.
/// </remarks>
internal interface ISqlUnitContext
{
    /// <summary>Gets the unit's open connection.</summary>
    SqlConnection Connection { get; }

    /// <summary>Gets the unit's transaction, which every command on <see cref="Connection"/> must use.</summary>
    SqlTransaction Transaction { get; }
}
