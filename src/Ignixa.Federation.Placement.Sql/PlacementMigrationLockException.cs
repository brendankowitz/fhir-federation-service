using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// <see cref="PlacementSchema.MigrateAsync(string, PlacementMigrationOptions, CancellationToken)"/> could not take the
/// migration applock: usually another migrator held it for the whole timeout; <see cref="Result"/> says which case.
/// Nothing was read or changed. Retry once the other migration finishes.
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
        : base(Describe(resource, timeout, result))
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

    private static string Describe(string resource, TimeSpan timeout, int result)
    {
        string reason = result switch
        {
            -1 => string.Create(
                CultureInfo.InvariantCulture,
                $"another migrator held it for the whole {timeout.TotalSeconds:0.###} s timeout; retry after it finishes"),
            -2 => "the lock request was cancelled; retry",
            -3 => "the lock request was chosen as a deadlock victim; retry",
            _ => "the lock call failed parameter validation or with another call error",
        };
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Could not acquire the migration applock '{resource}' (sp_getapplock returned {result}): {reason}. Nothing was read or changed.");
    }
}
