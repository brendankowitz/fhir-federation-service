namespace Ignixa.Federation.Placement.Sql;

/// <summary>Settings for <see cref="PlacementSchema.MigrateAsync(string, PlacementMigrationOptions, CancellationToken)"/>.</summary>
public sealed class PlacementMigrationOptions
{
    /// <summary>The default <see cref="LockTimeout"/> and <see cref="StatementLockTimeout"/>: 60 seconds.</summary>
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _lockTimeout = DefaultLockTimeout;
    private readonly TimeSpan _statementLockTimeout = DefaultLockTimeout;

    /// <summary>
    /// Gets how long a migrator waits for the migration applock before failing with
    /// <see cref="PlacementMigrationLockException"/>. From 1 ms to <see cref="int.MaxValue"/> ms; sub-millisecond parts round
    /// up, because <c>sp_getapplock</c> takes whole milliseconds.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 ms or above <see cref="int.MaxValue"/> ms.</exception>
    public TimeSpan LockTimeout
    {
        get => _lockTimeout;
        init => _lockTimeout = InMillisecondRange(value);
    }

    /// <summary>
    /// Gets how long each statement of a script waits for a lock, such as the schema lock an <c>ALTER TABLE</c> needs,
    /// before it fails with SQL error 1222 and the script rolls back. The runner sends it as <c>SET LOCK_TIMEOUT</c>, so a
    /// script blocked by a writer that was not drained fails instead of waiting indefinitely with the applock held. From
    /// 1 ms to <see cref="int.MaxValue"/> ms; sub-millisecond parts round up.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 ms or above <see cref="int.MaxValue"/> ms.</exception>
    public TimeSpan StatementLockTimeout
    {
        get => _statementLockTimeout;
        init => _statementLockTimeout = InMillisecondRange(value);
    }

    /// <summary>Returns <paramref name="timeout"/> in whole milliseconds, rounded up, as SQL Server's lock timeouts take it.</summary>
    internal static int Milliseconds(TimeSpan timeout) => (int)Math.Min(Math.Ceiling(timeout.TotalMilliseconds), int.MaxValue);

    private static TimeSpan InMillisecondRange(TimeSpan value)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromMilliseconds(int.MaxValue));
        return value;
    }
}
