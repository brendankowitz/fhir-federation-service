using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// The embedded migration catalog is invalid: a script is misnamed, numbered with a gap or duplicate, not UTF-8, blank,
/// or split with <c>GO</c>; a script sits under an unregistered set folder; a set is registered twice; or the embedded
/// schema manifest is missing, malformed, names other sets, or is stale (generated before a set's last script was added
/// or changed). This is a defect in the binary, found when the catalog loads, before any database is touched.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "Every catalog failure names the offending script or set; there is no inner exception to wrap.")]
public sealed class MigrationCatalogException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="MigrationCatalogException"/> class.</summary>
    /// <param name="message">What is wrong, naming the script or set.</param>
    public MigrationCatalogException(string message)
        : base(message)
    {
    }
}
