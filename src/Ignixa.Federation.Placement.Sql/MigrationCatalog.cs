using System.Reflection;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// The ordered migration sets and their embedded scripts. <see cref="Default"/> is the one registration point for the
/// placement store: <see cref="RegisteredSets"/> lists every set, in the order a migration applies them.
/// </summary>
/// <remarks>
/// <para>
/// A set is a folder of embedded scripts, <c>Migrations/{set}/{NNNN}_{name}.sql</c>, with exactly one owner, and it owns
/// the SQL schema of the same name. Within a set, versions are four digits, contiguous from 0001. Sets apply in
/// registration order, then by version. There is no reflection or assembly scanning: adding a set means adding its
/// folder and one entry in <see cref="RegisteredSets"/>. Loading fails fast on a malformed name, a duplicate or missing
/// version, or a script under an unregistered folder.
/// </para>
/// <para>
/// No foreign key crosses sets. A set's objects reference only its own schema, so each owner numbers and evolves their
/// set without coordinating with any other, with one exception: two <c>[placement]</c> procedures reach <c>[unit]</c>
/// objects by ownership chaining. <c>[placement].[AdvanceCatalogCounter]</c> reads <c>[unit].[Seal]</c> and updates
/// <c>[unit].[Attempt]</c>, using <c>[unit].[Attempt]</c>'s <c>AttemptId</c>, <c>CatalogCount</c> and
/// <c>CatalogFirst</c> and <c>[unit].[Seal]</c>'s <c>AttemptId</c>. <c>[placement].[InsertAttempt]</c> inserts into and
/// reads back <c>[unit].[Attempt]</c>, using its <c>AttemptId</c>, <c>AttemptSeq</c>, <c>ActivationId</c>,
/// <c>UnitBinding</c>, <c>ManifestContentHash</c>, <c>CatalogCount</c> and <c>CatalogFirst</c>. A change to those
/// columns or to either schema's owner is made in step with the procedures, under the one owner both schemas share
/// (<c>dbo</c>, checked by a container test, not by this runner).
/// </para>
/// <para>
/// Batch rule: each script is one T-SQL batch with no <c>GO</c> line. A script that creates a schema, procedure,
/// function, view or trigger contains only that one statement, because T-SQL requires each to start its batch; anything
/// else may be combined. Scripts use only DDL that is legal inside a user transaction, and never control the transaction
/// or change database: no line starts with <c>BEGIN TRAN</c>, <c>COMMIT</c>, <c>ROLLBACK</c>, <c>SAVE TRAN</c> or
/// <c>USE</c>.
/// </para>
/// <para>
/// Exact comparison rule: every character column of a table, view, table-valued function or table type in a registered
/// schema declares a <c>_BIN2</c> collation
/// (<c>Latin1_General_100_BIN2</c>, or <c>Latin1_General_100_BIN2_UTF8</c> for <c>varchar</c>), and persisted keys and
/// identity bytes use <c>binary</c> or <c>varbinary</c>. FHIR ids are case-sensitive; a database's default collation
/// usually is not.
/// </para>
/// </remarks>
internal sealed partial class MigrationCatalog
{
    /// <summary>The set that creates <c>[control].[SchemaMigration]</c>; every catalog applies it first.</summary>
    public const string ControlSet = "control";

    /// <summary>The longest set name <c>[control].[SchemaMigration].[Set]</c> holds.</summary>
    internal const int MaxSetNameLength = 32;

    /// <summary>
    /// The placement store's sets, in application order. <c>control</c> (Linden): the <c>control</c> schema and the
    /// migration history. <c>unit</c> (Rowan): the activation row and the gate tables. <c>ledger</c> (Rowan): the
    /// mutation ledger. <c>placement</c> (Linden): the placement catalog.
    /// </summary>
    internal static readonly IReadOnlyList<string> RegisteredSets = [ControlSet, "unit", "ledger", "placement"];

    /// <summary>The resource folder that holds the embedded scripts, one folder per set.</summary>
    internal const string ResourceRoot = "Migrations";

    private static readonly Lazy<MigrationCatalog> DefaultCatalog = new(() =>
    {
        var assembly = typeof(MigrationCatalog).Assembly;
        return new MigrationCatalog(
            Load(assembly, ResourceRoot, RegisteredSets),
            SchemaManifest.Parse(ReadResource(assembly, SchemaManifest.ResourceName)));
    });

    /// <param name="sets">The sets in application order; the first is <see cref="ControlSet"/>, and names are distinct.</param>
    /// <param name="manifest">
    /// The shape a clean install of <paramref name="sets"/> produces, which verification then requires. Required so
    /// that skipping the shape check is a visible choice: only test catalogs, whose sets have no manifest, pass null.
    /// </param>
    /// <exception cref="MigrationCatalogException">
    /// The first set is not <see cref="ControlSet"/>, a name repeats, or <paramref name="manifest"/> does not name
    /// exactly these sets, each tied to its current scripts.
    /// </exception>
    public MigrationCatalog(IReadOnlyList<MigrationSet> sets, SchemaManifest? manifest)
    {
        if (sets.Count == 0 || sets[0].Name != ControlSet)
        {
            throw new MigrationCatalogException($"The first migration set must be '{ControlSet}', which creates the history table.");
        }

        if (sets.GroupBy(set => set.Name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } repeated)
        {
            throw new MigrationCatalogException($"Migration set '{repeated.Key}' is registered more than once.");
        }

        manifest?.RequireTiedTo(sets);
        Sets = sets;
        Manifest = manifest;
    }

    /// <summary>Gets the placement store's catalog, loaded from this assembly on first use.</summary>
    /// <exception cref="MigrationCatalogException">
    /// The embedded scripts break a catalog rule, or the embedded schema manifest is missing, malformed or stale.
    /// </exception>
    public static MigrationCatalog Default => DefaultCatalog.Value;

    /// <summary>Gets the sets in application order.</summary>
    public IReadOnlyList<MigrationSet> Sets { get; }

    /// <summary>Gets the clean-install shape verification requires; null when this catalog has none.</summary>
    public SchemaManifest? Manifest { get; }

    /// <summary>
    /// Loads the named sets from the resources under <c>{root}/</c> in <paramref name="assembly"/>. Every resource under
    /// the root must sit directly in a named set's folder and be named exactly <c>NNNN_name.sql</c>; the build embeds
    /// every file under <c>Migrations</c>, so a misnamed file is refused here rather than silently skipped.
    /// </summary>
    /// <param name="assembly">The assembly whose embedded resources hold the scripts.</param>
    /// <param name="root">The resource folder holding one folder per set, such as <c>Migrations</c>.</param>
    /// <param name="setNames">The sets to load, in application order. A set with no scripts loads as empty.</param>
    /// <exception cref="MigrationCatalogException">A set name or script breaks a catalog rule.</exception>
    public static IReadOnlyList<MigrationSet> Load(Assembly assembly, string root, IReadOnlyList<string> setNames)
    {
        var scripts = new Dictionary<string, List<MigrationScript>>(StringComparer.Ordinal);
        foreach (string setName in setNames)
        {
            if (!SetNamePattern().IsMatch(setName) || setName.Length > MaxSetNameLength)
            {
                throw new MigrationCatalogException(
                    $"Migration set name '{setName}' must be a lowercase letter, then lowercase letters or digits, at most {MaxSetNameLength} characters.");
            }

            if (!scripts.TryAdd(setName, []))
            {
                throw new MigrationCatalogException($"Migration set '{setName}' is registered more than once.");
            }
        }

        string prefix = root + "/";
        foreach (string resource in assembly.GetManifestResourceNames())
        {
            // MSBuild's RecursiveDir carries the build host's separator.
            string path = resource.Replace('\\', '/');
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            string[] parts = path[prefix.Length..].Split('/');
            if (parts.Length != 2)
            {
                throw new MigrationCatalogException(
                    $"Embedded resource '{path}' must sit directly in a set folder: {root}/{{set}}/NNNN_name.sql.");
            }

            if (!scripts.TryGetValue(parts[0], out List<MigrationScript>? setScripts))
            {
                throw new MigrationCatalogException(
                    $"Embedded resource '{path}' is under '{parts[0]}', which is not a registered migration set. Register the set in the catalog, or move the script.");
            }

            setScripts.Add(MigrationScript.Parse(parts[0], parts[1], ReadResource(assembly, resource)));
        }

        return [.. setNames.Select(name => new MigrationSet(name, Ordered(name, scripts[name])))];
    }

    /// <summary>
    /// Compares the recorded history with this catalog and returns the scripts still to apply, in application order.
    /// </summary>
    /// <param name="history">Every row of <c>[control].[SchemaMigration]</c>, in any order.</param>
    /// <exception cref="PlacementSchemaException">
    /// The history names a set or version this catalog does not know (<see cref="PlacementSchemaFailure.Ahead"/>), has a
    /// gap or is out of order within a set (<see cref="PlacementSchemaFailure.BrokenHistory"/>), or records a name or
    /// checksum that differs from the embedded script (<see cref="PlacementSchemaFailure.Drift"/>).
    /// </exception>
    public IReadOnlyList<MigrationScript> Pending(IReadOnlyCollection<AppliedMigration> history)
    {
        var known = Sets.ToDictionary(set => set.Name, StringComparer.Ordinal);
        if (history.Select(row => row.Set).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .FirstOrDefault(set => !known.ContainsKey(set)) is { } unknownSet)
        {
            throw new PlacementSchemaException(
                PlacementSchemaFailure.Ahead,
                $"The database's history records migration set '{unknownSet}', which this binary does not know. The database is ahead of this binary; deploy the newer version.");
        }

        var appliedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (MigrationSet set in Sets)
        {
            AppliedMigration[] rows = [.. history.Where(row => row.Set == set.Name).OrderBy(row => row.Version)];
            for (int i = 0; i < rows.Length; i++)
            {
                if (rows[i].Version != i + 1)
                {
                    throw new PlacementSchemaException(
                        PlacementSchemaFailure.BrokenHistory,
                        $"The history of set '{set.Name}' has a gap: version {i + 1} is missing before version {rows[i].Version}.");
                }

                if (i > 0 && rows[i].Sequence <= rows[i - 1].Sequence)
                {
                    throw new PlacementSchemaException(
                        PlacementSchemaFailure.BrokenHistory,
                        $"The history of set '{set.Name}' is out of order: version {rows[i].Version} was applied before version {rows[i - 1].Version}.");
                }
            }

            if (rows.Length > set.Scripts.Count)
            {
                throw new PlacementSchemaException(
                    PlacementSchemaFailure.Ahead,
                    $"The database's history records set '{set.Name}' at version {rows.Length}, but this binary knows only {set.Scripts.Count}. The database is ahead of this binary; deploy the newer version.");
            }

            foreach (AppliedMigration row in rows)
            {
                MigrationScript script = set.Scripts[row.Version - 1];
                if (row.Name != script.Name || !row.Sha256.AsSpan().SequenceEqual(script.Sha256.AsSpan()))
                {
                    throw new PlacementSchemaException(
                        PlacementSchemaFailure.Drift,
                        $"Applied script '{script.Id}' differs from the embedded script: the history records '{row.Name}' with a different name or checksum. Applied scripts never change; add a new script instead.");
                }
            }

            appliedCounts[set.Name] = rows.Length;
        }

        return [.. Sets.SelectMany(set => set.Scripts.Skip(appliedCounts[set.Name]))];
    }

    private static List<MigrationScript> Ordered(string setName, List<MigrationScript> scripts)
    {
        scripts.Sort((left, right) => left.Version.CompareTo(right.Version));
        for (int i = 0; i < scripts.Count; i++)
        {
            int expected = i + 1;
            if (scripts[i].Version < expected)
            {
                throw new MigrationCatalogException(
                    $"Migration set '{setName}' has more than one script with version {scripts[i].Version:D4}.");
            }

            if (scripts[i].Version > expected)
            {
                throw new MigrationCatalogException(
                    $"Migration set '{setName}' is missing version {expected:D4}; versions are contiguous from 0001.");
            }
        }

        return scripts;
    }

    private static byte[] ReadResource(Assembly assembly, string resource)
    {
        using Stream stream = assembly.GetManifestResourceStream(resource)
            ?? throw new MigrationCatalogException($"Embedded resource '{resource}' could not be opened.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    [GeneratedRegex("^[a-z][a-z0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SetNamePattern();
}
