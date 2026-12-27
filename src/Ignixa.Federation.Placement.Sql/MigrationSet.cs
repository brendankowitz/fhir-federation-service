namespace Ignixa.Federation.Placement.Sql;

/// <summary>One registered set's scripts, in version order: versions 1 to <c>Scripts.Count</c> with no gaps.</summary>
internal sealed class MigrationSet
{
    /// <param name="name">The set's name, which is also the SQL schema it owns.</param>
    /// <param name="scripts">The scripts, already sorted and checked to be contiguous from version 1.</param>
    internal MigrationSet(string name, IReadOnlyList<MigrationScript> scripts)
    {
        Name = name;
        Scripts = scripts;
    }

    /// <summary>Gets the set's name, which is also the SQL schema it owns.</summary>
    public string Name { get; }

    /// <summary>Gets the scripts; <c>Scripts[i].Version</c> is <c>i + 1</c>.</summary>
    public IReadOnlyList<MigrationScript> Scripts { get; }
}
