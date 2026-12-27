namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>What became of a SQL placement unit's transaction, as far as the unit can know.</summary>
internal enum SqlUnitCommit
{
    /// <summary>COMMIT was not sent and the transaction has not ended.</summary>
    NotSent = 0,

    /// <summary>The transaction was rolled back without COMMIT ever being sent: known not to have committed.</summary>
    RolledBack,

    /// <summary>The server confirmed COMMIT.</summary>
    Committed,

    /// <summary>COMMIT was sent, or may have been, and no confirmation arrived: never treated as rolled back.</summary>
    Unknown,
}
