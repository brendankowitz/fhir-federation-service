using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// <see cref="PlacementSchema.MigrateAsync(string, PlacementMigrationOptions, CancellationToken)"/> could not take the
/// migration applock within its timeout: another migrator holds it. Nothing was read or changed. Retry once the other
/// migration finishes.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "The failure is fully described by the lock, the timeout and sp_getapplock's result.")]
public sealed class PlacementMigrationLockException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PlacementMigrationLockException"/> class.</summary>
    /// <param name="resource">The applock resource name.</param>
    /// <param name="timeout">How long the migrator waited.</param>
    /// <param name="result">The negative value <c>sp_getapplock</c> returned.</param>
    public PlacementMigrationLockException(string resource, TimeSpan timeout, int result)
        : base(string.Create(
            CultureInfo.InvariantCulture,
            $"Could not acquire the migration applock '{resource}' within {timeout.TotalSeconds:0.###} s (sp_getapplock returned {result}). Another migrator holds it; retry after it finishes."))
    {
        Resource = resource;
        Timeout = timeout;
        Result = result;
    }

    /// <summary>Gets the applock resource name.</summary>
    public string Resource { get; }

    /// <summary>Gets how long the migrator waited for the lock.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>Gets the value <c>sp_getapplock</c> returned: -1 timed out, -2 cancelled, -3 deadlock victim, -999 call error.</summary>
    public int Result { get; }
}
