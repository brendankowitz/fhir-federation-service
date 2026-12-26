namespace Ignixa.Federation.Placement.Sql;

/// <summary>Settings for <see cref="PlacementSchema.MigrateAsync(string, PlacementMigrationOptions, CancellationToken)"/>.</summary>
public sealed class PlacementMigrationOptions
{
    /// <summary>The default <see cref="LockTimeout"/>: 60 seconds.</summary>
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _lockTimeout = DefaultLockTimeout;

    /// <summary>
    /// Gets how long a migrator waits for the migration applock before failing with
    /// <see cref="PlacementMigrationLockException"/>. From 1 ms to <see cref="int.MaxValue"/> ms; sub-millisecond parts round
    /// up, because <c>sp_getapplock</c> takes whole milliseconds.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 ms or above <see cref="int.MaxValue"/> ms.</exception>
    public TimeSpan LockTimeout
    {
        get => _lockTimeout;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.FromMilliseconds(1));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromMilliseconds(int.MaxValue));
            _lockTimeout = value;
        }
    }
}
