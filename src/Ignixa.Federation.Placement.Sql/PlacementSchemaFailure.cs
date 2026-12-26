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

    /// <summary>The identity cannot read the metadata of a registered schema, so the collation rule cannot be checked.</summary>
    MetadataNotVisible,

    /// <summary>Migration was attempted by an identity that is not a member of <c>db_owner</c>.</summary>
    NotMigrator,

    /// <summary>
    /// The migration session no longer held the migration applock when a script was about to be recorded, so another
    /// migrator could have run concurrently. That script rolled back; earlier scripts of the run stay committed.
    /// </summary>
    LockLost,

    /// <summary>
    /// A script ended with a different transaction count, a doomed or missing transaction, or a different current database
    /// than it started with. Usually that script rolled back and earlier scripts of the run stay committed. When the count
    /// is 0, the script ended the runner's transaction itself: work before its COMMIT, or after its ROLLBACK, may be
    /// committed without a history row. Inspect the set's schema and repair by hand before rerunning.
    /// </summary>
    ScriptChangedSession,
}
