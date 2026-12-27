using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>
/// What a provider sharing a placement unit borrows from it: the unit's open connection and its transaction, nothing
/// else. The catalog and the ledger run their statements here and never begin, commit or roll back the transaction,
/// take an application lock or dispose either object; the unit owns all of that.
/// </summary>
/// <remarks>
/// <para>
/// A provider must never commit, roll back or replace the unit's transaction, by API or by T-SQL (<c>COMMIT</c>,
/// <c>ROLLBACK</c>, <c>BEGIN TRANSACTION</c>, <c>SAVE TRANSACTION</c> or a procedure that does). The unit's outcome rests on
/// it: when the unit finds its transaction already ended before it sent COMMIT, it reports the transaction rolled back,
/// which is true only because nothing but the server (a deadlock, an error under <c>XACT_ABORT</c>, a dead session) can
/// have ended it.
/// </para>
/// <para>
/// A provider that inserts or changes a catalog or ledger row through the unit must record the effective change on
/// the unit (<c>SqlPlacementUnitOfWork.RecordEffectiveChange</c>) <em>before</em> its first write, and doom the unit if
/// the write fails. Otherwise the unit would commit the row as a unit with no effective change, without evidence or a
/// seal. The unit cannot detect a forgotten record: the runtime identity has no grant to read the transaction's log
/// usage (<c>sys.dm_tran_database_transactions</c>), so this, like never ending the transaction, is a provider
/// obligation.
/// </para>
/// <para>
/// Reads after the unit's locks are taken must be latest-committed: the database runs READ_COMMITTED_SNAPSHOT, so a
/// provider reads with <c>WITH (READCOMMITTEDLOCK)</c> rather than from the row-version store. Both properties throw
/// <see cref="InvalidOperationException"/> once the unit is committing, committed, doomed or disposed.
/// </para>
/// </remarks>
internal interface ISqlUnitContext
{
    /// <summary>Gets the unit's open connection.</summary>
    SqlConnection Connection { get; }

    /// <summary>Gets the unit's transaction, which every command on <see cref="Connection"/> must use.</summary>
    SqlTransaction Transaction { get; }
}
