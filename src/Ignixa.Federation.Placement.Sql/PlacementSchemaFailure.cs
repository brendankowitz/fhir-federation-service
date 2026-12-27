namespace Ignixa.Federation.Placement.Sql;

/// <summary>Why <see cref="PlacementSchema"/> refused a database. Every case is fail-closed: nothing is repaired.</summary>
public enum PlacementSchemaFailure
{
    /// <summary>An applied script's recorded name or checksum differs from the embedded script with that version.</summary>
    Drift,

    /// <summary>The history records a set or version this binary does not know: the database is ahead of it.</summary>
    Ahead,

    /// <summary>A set's history has a gap, does not start at version 1, or was applied out of version order.</summary>
    BrokenHistory,

    /// <summary>The database's READ_COMMITTED_SNAPSHOT setting is OFF, or could not be read.</summary>
    ReadCommittedSnapshotOff,

    /// <summary>Embedded scripts are not yet applied: the database is behind this binary. Only verification refuses this.</summary>
    Pending,

    /// <summary>A character column in a registered schema has a collation that is not <c>_BIN2</c> or <c>_BIN2_UTF8</c>.</summary>
    NonBinaryCollation,

    /// <summary>
    /// A registered schema with applied scripts is missing, or the identity lacks <c>VIEW DEFINITION</c> on it, so the
    /// collation rule and the schema shape cannot be checked. Without the grant the two cases look the same; the
    /// message names the schema.
    /// </summary>
    MetadataNotVisible,

    /// <summary>
    /// Migration was attempted by an identity that is not a member of <c>db_owner</c>, which this runner requires of a
    /// migrator; SQL Server itself needs less for the DDL.
    /// </summary>
    NotMigrator,

    /// <summary>
    /// The migration session no longer held the migration applock when a script was about to be recorded, or when its
    /// history rows had been inserted, right before the commit, so another migrator could have run concurrently. That
    /// script rolled back; earlier scripts of the run stay committed.
    /// </summary>
    LockLost,

    /// <summary>
    /// A script ended with a different transaction count, a doomed or missing transaction, a different current database,
    /// or a different transaction (<c>CURRENT_TRANSACTION_ID()</c>) than it started with, or an EXEC or procedure call in it
    /// changed the transaction count (SQL Server error 266, the inner exception). Usually that script rolled back and
    /// earlier scripts of the run stay committed. When the count is 0, the transaction id changed or error 266 was raised,
    /// the script ended the runner's transaction itself, or may have: its work may be committed without a history row.
    /// Inspect the set's schema and repair by hand before rerunning. The same session checks run again just before the
    /// commit, after the history inserts, where only a trigger on the history table could have changed the session; if
    /// that trigger ended the transaction, the history rows may be committed with the script.
    /// </summary>
    ScriptChangedSession,

    /// <summary>
    /// The server reports that the session's database (<c>DB_NAME()</c>) is <c>master</c>, <c>model</c>, <c>msdb</c> or
    /// <c>tempdb</c>, which is never the placement store. The server resolves the connection string's name by its own
    /// collation, so a spelling the connection-string check did not recognize can still land here. Nothing was read or
    /// changed.
    /// </summary>
    SystemDatabase,

    /// <summary>
    /// The fully applied schemas differ from the clean-install manifest this binary embeds in a compared property: an
    /// object in a registered schema was added or dropped, or a compared property of one changed, outside the runner.
    /// The compared properties are objects by name and type; columns; keys and indexes, with their behavioural options;
    /// check, default and foreign key constraints; and module definitions. Some properties are not compared; see
    /// docs/vnext/placement-sql.md, "What verification proves". Only verification checks this; the message names the
    /// first differences, expected against found.
    /// </summary>
    SchemaShapeMismatch,

    /// <summary>
    /// The database's <c>DELAYED_DURABILITY</c> is <c>FORCED</c> (or not visible): the server acknowledges commits before
    /// their log is on disk, so a crash could lose ledger commits and encryption counts the gateway already acted on
    /// (#141). <c>DISABLED</c> and <c>ALLOWED</c> are accepted. The migrator never changes the setting. Nothing was read or
    /// changed.
    /// </summary>
    DelayedDurabilityForced,
}
