using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>
/// Reads the shape of the registered schemas from the catalog views, read-only, as <see cref="SchemaShape"/>s that the
/// <see cref="SchemaManifest"/> compares and is generated from.
/// </summary>
/// <remarks>
/// <para>
/// Compared: every object SQL Server lists in the schema (tables, views, modules, constraints, triggers, sequences,
/// synonyms), user-defined types and table types; each column's type, collation, identity, computed definition,
/// <c>SPARSE</c>, <c>ROWGUIDCOL</c>, <c>FILESTREAM</c> and masked flags and nullability, and the column order; a rule
/// or standalone default (<c>sp_bindrule</c>, <c>sp_bindefault</c>) bound to a column, wherever that object lives,
/// which no clean install has, so the binding is read into the column and refused; each index on a table or view with
/// its kind, uniqueness, keys and their direction, included columns in their declared
/// order, filter, disabled state, and the options that change behaviour (<c>IGNORE_DUP_KEY</c>,
/// <c>ALLOW_ROW_LOCKS</c>, <c>ALLOW_PAGE_LOCKS</c>); each check, default and foreign key constraint's definition,
/// enabled and trusted state; each module's text; and whether a trigger is disabled.
/// </para>
/// <para>
/// Not compared: permissions and ownership; statistics; storage (fill factor, padding, compression, partitioning,
/// filegroups, data and text-image spaces); the other index options (<c>OPTIMIZE_FOR_SEQUENTIAL_KEY</c>,
/// <c>STATISTICS_NORECOMPUTE</c>); sequence properties; alias-type definitions; indexes and constraints on table types
/// (the server names them, differently in every install); <c>NOT FOR REPLICATION</c> on identities, constraints and
/// triggers; module options (schema binding, <c>EXECUTE AS</c>, ANSI settings) except as they appear in the module's
/// text; extended properties; XML schema collections; full-text, XML and spatial index details; column encryption and
/// the definition of a column's masking function (whether it is masked is compared); temporal and ledger-table
/// settings; change tracking; database- and DDL-level triggers; row-level
/// security predicates (a security policy in a registered schema is compared only as an object, and one in another
/// schema is not seen, even when it binds a table here); and anything else outside the registered schemas. An identity
/// sees only what it may: verification first requires <c>VIEW DEFINITION</c> on every schema with applied scripts,
/// which is every registered set, because each set's first script creates its schema. A registered schema that is
/// missing fails that check too, as <see cref="PlacementSchemaFailure.MetadataNotVisible"/>: without the grant the
/// two cases look the same. That check is schema-level and does not prove every object is visible, and the read and
/// its count backstop share the same filtered catalog views, so an object-level <c>DENY</c> hides an extra object
/// from verification and makes a hidden expected one read as drift: the reader detects accidental drift, not objects
/// an administrator hides from it.
/// </para>
/// <para>
/// Fail closed: a value the reader cannot resolve (a column whose type, bound rule or bound default, a constraint whose
/// column, a foreign key whose referenced table, or a trigger whose state the identity cannot see) is read as an
/// <c>(unresolved ...)</c> marker in place of the value, never dropped, so it differs from the manifest. Each schema is
/// matched by id and its name is compared ordinally, so a case-insensitive catalog cannot pass <c>[Placement]</c> for
/// <c>placement</c>. Objects
/// flagged <c>is_ms_shipped</c> are read like any other. A backstop then compares two counts per schema with what the
/// read produced, and reports a gap as a discrepancy of the schema. The object count uses the read's own predicates,
/// so it catches a row the read lost, not an object the read does not select. The column count covers every column
/// on every object in the schema, so it also catches objects whose columns the read does not read, such as CLR
/// table-valued functions.
/// </para>
/// </remarks>
internal static class SchemaShapeReader
{
    // One row per object (part NULL) and one per part, keyed by schema id; then one row per requested schema with its
    // id, its name as the catalog spells it, and the catalog's object and column counts. Schemas are matched by id, as
    // in SchemaDatabase.FindNonBinaryColumnsAsync, because SCHEMA_ID resolves under the catalog collation; the spelled
    // name is compared in C#. The joins that resolve a value (types, columns, referenced objects, bound rules and
    // defaults, trigger state) are outer joins whose miss yields a marker; the joins that select an arm's rows stay
    // inner, because a part they drop reads as "expected ..., found none". A column's binding to a rule or to a
    // standalone default (one that is not a default constraint on that column) is appended to its spelling only when
    // present, so a clean install, which binds none, reads exactly as before. Nothing filters on is_ms_shipped: a clean
    // install ships no such object in these schemas, and sp_MS_marksystemobject must not hide one from verification. A
    // table type's columns hang off its type_table_object_id, whose sys.objects row has a generated name, so table
    // types come from sys.table_types and their 'TT' rows are skipped. A table type's constraints hang off that same
    // row and are named by the server too, so they are skipped as well: any name of theirs would differ in every
    // install. The catalog views mix collations (the *_desc columns are Latin1_General_CI_AS_KS_WS, names follow the
    // catalog collation), so every concatenation starts with an explicitly collated empty string, which settles its
    // result's collation instead of raising a conflict.
    private const string ShapeQuery =
        """
        WITH [schemas] AS
        (
            SELECT SCHEMA_ID([value]) AS [schema_id] FROM STRING_SPLIT(@schemas, N',')
        ),
        [objects] AS
        (
            SELECT [o].[object_id], [o].[schema_id], [o].[name], [o].[type], [o].[type_desc], [o].[parent_object_id]
            FROM [sys].[objects] AS [o]
            WHERE [o].[type] <> 'TT'
              AND [o].[schema_id] IN (SELECT [schema_id] FROM [schemas])
              AND NOT EXISTS
              (
                  SELECT 1 FROM [sys].[table_types] AS [tt] WHERE [tt].[type_table_object_id] = [o].[parent_object_id]
              )
            UNION ALL
            SELECT [t].[type_table_object_id], [t].[schema_id], [t].[name], 'TT', N'TABLE_TYPE', 0
            FROM [sys].[table_types] AS [t]
            WHERE [t].[schema_id] IN (SELECT [schema_id] FROM [schemas])
        ),
        [columns] AS
        (
            SELECT [o].[schema_id], [o].[name] AS [object], [o].[type_desc], [c].[column_id], [c].[name],
                CONCAT(
                    N'' COLLATE Latin1_General_100_BIN2,
                    CASE
                        WHEN [t].[user_type_id] IS NULL
                            THEN CONCAT(N'(unresolved type: user_type_id ', [c].[user_type_id], N')')
                        WHEN [t].[is_user_defined] = 1
                            THEN CONCAT(
                                ISNULL(
                                    QUOTENAME(SCHEMA_NAME([t].[schema_id])),
                                    CONCAT(N'(unresolved schema: schema_id ', [t].[schema_id], N')')),
                                N'.', QUOTENAME([t].[name]))
                        WHEN [t].[name] IN (N'varchar', N'char', N'varbinary', N'binary')
                            THEN CONCAT([t].[name], N'(',
                                IIF([c].[max_length] = -1, N'max', CONVERT(nvarchar(11), [c].[max_length])), N')')
                        WHEN [t].[name] IN (N'nvarchar', N'nchar')
                            THEN CONCAT([t].[name], N'(',
                                IIF([c].[max_length] = -1, N'max', CONVERT(nvarchar(11), [c].[max_length] / 2)), N')')
                        WHEN [t].[name] IN (N'decimal', N'numeric')
                            THEN CONCAT([t].[name], N'(', [c].[precision], N', ', [c].[scale], N')')
                        WHEN [t].[name] IN (N'datetime2', N'time', N'datetimeoffset')
                            THEN CONCAT([t].[name], N'(', [c].[scale], N')')
                        WHEN [t].[name] = N'float' THEN CONCAT([t].[name], N'(', [c].[precision], N')')
                        WHEN [t].[name] IN (N'bigint', N'int', N'smallint', N'tinyint', N'bit', N'money',
                            N'smallmoney', N'real', N'date', N'datetime', N'smalldatetime', N'uniqueidentifier',
                            N'text', N'ntext', N'image', N'xml', N'sql_variant', N'timestamp', N'hierarchyid',
                            N'geometry', N'geography', N'sysname')
                            THEN [t].[name]
                        ELSE CONCAT([t].[name], N'(max_length=', [c].[max_length], N', precision=', [c].[precision],
                            N', scale=', [c].[scale], N')')
                    END,
                    N' COLLATE ' + [c].[collation_name],
                    N' IDENTITY(' + CONVERT(nvarchar(40), [ic].[seed_value]) + N', '
                        + CONVERT(nvarchar(40), [ic].[increment_value]) + N')',
                    N' AS ' + [cc].[definition] + IIF([cc].[is_persisted] = 1, N' PERSISTED', N''),
                    IIF([c].[is_sparse] = 1, N' SPARSE', N''),
                    IIF([c].[is_rowguidcol] = 1, N' ROWGUIDCOL', N''),
                    IIF([c].[is_filestream] = 1, N' FILESTREAM', N''),
                    IIF([c].[is_masked] = 1, N' MASKED', N''),
                    IIF([c].[is_nullable] = 1, N' NULL', N' NOT NULL'),
                    IIF(
                        [c].[rule_object_id] = 0,
                        N'',
                        CONCAT(N' BOUND RULE ',
                            IIF(
                                [br].[object_id] IS NULL,
                                CONCAT(N'(unresolved rule: object_id ', [c].[rule_object_id], N')'),
                                CONCAT(
                                    ISNULL(
                                        QUOTENAME(SCHEMA_NAME([br].[schema_id])),
                                        CONCAT(N'(unresolved schema: schema_id ', [br].[schema_id], N')')),
                                    N'.', QUOTENAME([br].[name]))))),
                    IIF(
                        [c].[default_object_id] = 0 OR [dc].[object_id] IS NOT NULL,
                        N'',
                        CONCAT(N' BOUND DEFAULT ',
                            IIF(
                                [bd].[object_id] IS NULL,
                                CONCAT(N'(unresolved default: object_id ', [c].[default_object_id], N')'),
                                CONCAT(
                                    ISNULL(
                                        QUOTENAME(SCHEMA_NAME([bd].[schema_id])),
                                        CONCAT(N'(unresolved schema: schema_id ', [bd].[schema_id], N')')),
                                    N'.', QUOTENAME([bd].[name])))))) AS [spelling]
            FROM [objects] AS [o]
            JOIN [sys].[columns] AS [c] ON [c].[object_id] = [o].[object_id]
            LEFT JOIN [sys].[types] AS [t] ON [t].[user_type_id] = [c].[user_type_id]
            LEFT JOIN [sys].[default_constraints] AS [dc]
                ON [dc].[object_id] = [c].[default_object_id]
                AND [dc].[parent_object_id] = [c].[object_id]
                AND [dc].[parent_column_id] = [c].[column_id]
            LEFT JOIN [sys].[objects] AS [br] ON [br].[object_id] = [c].[rule_object_id]
            LEFT JOIN [sys].[objects] AS [bd] ON [bd].[object_id] = [c].[default_object_id]
            LEFT JOIN [sys].[identity_columns] AS [ic]
                ON [ic].[object_id] = [c].[object_id] AND [ic].[column_id] = [c].[column_id]
            LEFT JOIN [sys].[computed_columns] AS [cc]
                ON [cc].[object_id] = [c].[object_id] AND [cc].[column_id] = [c].[column_id]
            WHERE [o].[type] IN ('U', 'V', 'IF', 'TF', 'TT')
        )
        SELECT [schema_id], [name], [type], [part], [value]
        FROM
        (
            SELECT [o].[schema_id], [o].[name], [o].[type_desc], NULL, NULL
            FROM [objects] AS [o]
            UNION ALL
            SELECT [o].[schema_id], [o].[name], [o].[type_desc], N'table',
                CONCAT(N'' COLLATE Latin1_General_100_BIN2,
                    ISNULL(
                        QUOTENAME([p].[name]),
                        CONCAT(N'(unresolved object: object_id ', [o].[parent_object_id], N')')))
            FROM [objects] AS [o]
            LEFT JOIN [sys].[objects] AS [p] ON [p].[object_id] = [o].[parent_object_id]
            WHERE [o].[parent_object_id] <> 0
            UNION ALL
            SELECT [schema_id], [object], [type_desc], N'column ' + QUOTENAME([name]), [spelling]
            FROM [columns]
            UNION ALL
            SELECT [schema_id], [object], [type_desc], N'column order',
                CONCAT(N'' COLLATE Latin1_General_100_BIN2,
                    STRING_AGG(CONVERT(nvarchar(max), QUOTENAME([name])), N', ') WITHIN GROUP (ORDER BY [column_id]))
            FROM [columns]
            GROUP BY [schema_id], [object], [type_desc]
            UNION ALL
            SELECT [o].[schema_id], [o].[name], [o].[type_desc], N'index ' + QUOTENAME([i].[name]),
                CONCAT(
                    N'' COLLATE Latin1_General_100_BIN2,
                    CASE
                        WHEN [i].[is_primary_key] = 1 THEN N'PRIMARY KEY '
                        WHEN [i].[is_unique_constraint] = 1 THEN N'UNIQUE CONSTRAINT '
                        WHEN [i].[is_unique] = 1 THEN N'UNIQUE '
                        ELSE N''
                    END,
                    [i].[type_desc],
                    N' (' + [k].[keys] + N')',
                    N' INCLUDE (' + [n].[includes] + N')',
                    N' WHERE ' + [i].[filter_definition],
                    IIF([i].[is_disabled] = 1, N' DISABLED', N''),
                    IIF([i].[ignore_dup_key] = 1, N' IGNORE_DUP_KEY', N''),
                    IIF([i].[allow_row_locks] = 0, N' NO_ROW_LOCKS', N''),
                    IIF([i].[allow_page_locks] = 0, N' NO_PAGE_LOCKS', N''))
            FROM [objects] AS [o]
            JOIN [sys].[indexes] AS [i] ON [i].[object_id] = [o].[object_id]
            OUTER APPLY
            (
                SELECT STRING_AGG(
                        CONVERT(
                            nvarchar(max),
                            ISNULL(
                                QUOTENAME([c].[name]),
                                CONCAT(N'(unresolved column: column_id ', [x].[column_id], N')'))
                            + IIF([x].[is_descending_key] = 1, N' DESC', N' ASC')),
                        N', ')
                    WITHIN GROUP (ORDER BY [x].[key_ordinal]) AS [keys]
                FROM [sys].[index_columns] AS [x]
                LEFT JOIN [sys].[columns] AS [c]
                    ON [c].[object_id] = [x].[object_id] AND [c].[column_id] = [x].[column_id]
                WHERE [x].[object_id] = [i].[object_id] AND [x].[index_id] = [i].[index_id] AND [x].[key_ordinal] > 0
            ) AS [k]
            OUTER APPLY
            (
                SELECT STRING_AGG(
                        CONVERT(
                            nvarchar(max),
                            ISNULL(
                                QUOTENAME([c].[name]),
                                CONCAT(N'(unresolved column: column_id ', [x].[column_id], N')'))),
                        N', ')
                    WITHIN GROUP (ORDER BY [x].[index_column_id]) AS [includes]
                FROM [sys].[index_columns] AS [x]
                LEFT JOIN [sys].[columns] AS [c]
                    ON [c].[object_id] = [x].[object_id] AND [c].[column_id] = [x].[column_id]
                WHERE [x].[object_id] = [i].[object_id] AND [x].[index_id] = [i].[index_id] AND [x].[key_ordinal] = 0
            ) AS [n]
            WHERE [o].[type] IN ('U', 'V') AND [i].[index_id] > 0
            UNION ALL
            SELECT [o].[schema_id], [o].[name], [o].[type_desc], N'definition',
                CONCAT(N'' COLLATE Latin1_General_100_BIN2, N'CHECK ', [cc].[definition],
                    IIF([cc].[is_disabled] = 1, N' DISABLED', N''),
                    IIF([cc].[is_not_trusted] = 1, N' NOT TRUSTED', N''))
            FROM [objects] AS [o]
            JOIN [sys].[check_constraints] AS [cc] ON [cc].[object_id] = [o].[object_id]
            UNION ALL
            SELECT [o].[schema_id], [o].[name], [o].[type_desc], N'definition',
                CONCAT(N'' COLLATE Latin1_General_100_BIN2,
                    N'DEFAULT ', [dc].[definition], N' FOR ',
                    ISNULL(
                        QUOTENAME([c].[name]),
                        CONCAT(N'(unresolved column: column_id ', [dc].[parent_column_id], N')')))
            FROM [objects] AS [o]
            JOIN [sys].[default_constraints] AS [dc] ON [dc].[object_id] = [o].[object_id]
            LEFT JOIN [sys].[columns] AS [c]
                ON [c].[object_id] = [dc].[parent_object_id] AND [c].[column_id] = [dc].[parent_column_id]
            UNION ALL
            SELECT [o].[schema_id], [o].[name], [o].[type_desc], N'definition',
                CONCAT(N'' COLLATE Latin1_General_100_BIN2,
                    N'FOREIGN KEY (', [f].[columns], N') REFERENCES ',
                    IIF(
                        [r].[object_id] IS NULL,
                        CONCAT(N'(unresolved object: object_id ', [fk].[referenced_object_id], N')'),
                        CONCAT(QUOTENAME(SCHEMA_NAME([r].[schema_id])), N'.', QUOTENAME([r].[name]))),
                    N' (', [f].[referenced], N') ON DELETE ',
                    REPLACE([fk].[delete_referential_action_desc], N'_', N' '), N' ON UPDATE ',
                    REPLACE([fk].[update_referential_action_desc], N'_', N' '),
                    IIF([fk].[is_disabled] = 1, N' DISABLED', N''),
                    IIF([fk].[is_not_trusted] = 1, N' NOT TRUSTED', N''))
            FROM [objects] AS [o]
            JOIN [sys].[foreign_keys] AS [fk] ON [fk].[object_id] = [o].[object_id]
            LEFT JOIN [sys].[objects] AS [r] ON [r].[object_id] = [fk].[referenced_object_id]
            CROSS APPLY
            (
                SELECT
                    STRING_AGG(
                        CONVERT(
                            nvarchar(max),
                            ISNULL(
                                QUOTENAME([pc].[name]),
                                CONCAT(N'(unresolved column: column_id ', [x].[parent_column_id], N')'))),
                        N', ')
                        WITHIN GROUP (ORDER BY [x].[constraint_column_id]),
                    STRING_AGG(
                        CONVERT(
                            nvarchar(max),
                            ISNULL(
                                QUOTENAME([rc].[name]),
                                CONCAT(N'(unresolved column: column_id ', [x].[referenced_column_id], N')'))),
                        N', ')
                        WITHIN GROUP (ORDER BY [x].[constraint_column_id])
                FROM [sys].[foreign_key_columns] AS [x]
                LEFT JOIN [sys].[columns] AS [pc]
                    ON [pc].[object_id] = [x].[parent_object_id] AND [pc].[column_id] = [x].[parent_column_id]
                LEFT JOIN [sys].[columns] AS [rc]
                    ON [rc].[object_id] = [x].[referenced_object_id] AND [rc].[column_id] = [x].[referenced_column_id]
                WHERE [x].[constraint_object_id] = [fk].[object_id]
            ) AS [f] ([columns], [referenced])
            UNION ALL
            SELECT [o].[schema_id], [o].[name], [o].[type_desc], N'definition',
                CONCAT(N'' COLLATE Latin1_General_100_BIN2, ISNULL([m].[definition], N'(encrypted)'))
            FROM [objects] AS [o]
            JOIN [sys].[sql_modules] AS [m] ON [m].[object_id] = [o].[object_id]
            UNION ALL
            SELECT [o].[schema_id], [o].[name], [o].[type_desc], N'disabled',
                IIF([tr].[object_id] IS NULL, N'(unresolved trigger)', N'true')
            FROM [objects] AS [o]
            LEFT JOIN [sys].[triggers] AS [tr] ON [tr].[object_id] = [o].[object_id]
            WHERE [o].[type] IN ('TR', 'TA') AND ([tr].[object_id] IS NULL OR [tr].[is_disabled] = 1)
            UNION ALL
            SELECT [t].[schema_id], [t].[name], N'TYPE', NULL, NULL
            FROM [sys].[types] AS [t]
            WHERE [t].[is_user_defined] = 1 AND [t].[is_table_type] = 0
              AND [t].[schema_id] IN (SELECT [schema_id] FROM [schemas])
        ) AS [shape] ([schema_id], [name], [type], [part], [value]);

        SELECT [s].[value], [i].[schema_id], SCHEMA_NAME([i].[schema_id]),
            (
                SELECT COUNT(*)
                FROM [sys].[objects] AS [o]
                WHERE [o].[schema_id] = [i].[schema_id]
                  AND NOT EXISTS
                  (
                      SELECT 1 FROM [sys].[objects] AS [p]
                      WHERE [p].[object_id] = [o].[parent_object_id] AND [p].[type] = 'TT'
                  )
            ),
            (
                SELECT COUNT(*)
                FROM [sys].[columns] AS [c]
                WHERE [c].[object_id] IN
                (
                    SELECT [o].[object_id] FROM [sys].[objects] AS [o] WHERE [o].[schema_id] = [i].[schema_id]
                )
            )
        FROM STRING_SPLIT(@schemas, N',') AS [s]
        CROSS APPLY (SELECT SCHEMA_ID([s].[value])) AS [i] ([schema_id]);
        """;

    /// <summary>Reads the shape of each schema in <paramref name="sets"/>.</summary>
    /// <param name="connection">An open connection to the placement database.</param>
    /// <param name="sets">The schemas to read: registered set names, which hold no comma.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// One shape per name in <paramref name="sets"/>, in the same order; empty for a schema with no objects. Each
    /// carries the <see cref="Discrepancies"/> of its schema.
    /// </returns>
    public static async Task<IReadOnlyList<SchemaShape>> ReadAsync(
        SqlConnection connection,
        IReadOnlyList<string> sets,
        CancellationToken cancellationToken)
    {
        var rows = new List<(int SchemaId, string Name, string Type, string? Part, string? Value)>();
        var labels = new List<(string Set, int? SchemaId, string? SchemaName, int Objects, int Columns)>();
        await using (SqlCommand command = Command(connection))
        {
            command.Parameters.Add(
                new SqlParameter("@schemas", SqlDbType.NVarChar, -1) { Value = string.Join(',', sets) });
            await using SqlDataReader reader =
                await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3),
                    await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetString(4)));
            }

            if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The schema shape query returned no schema result set.");
            }

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var schemaKnown = !await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false);
                labels.Add((
                    reader.GetString(0),
                    schemaKnown ? reader.GetInt32(1) : null,
                    await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4)));
            }
        }

        return [.. sets.Select(set =>
        {
            var label = labels.Single(l => string.Equals(l.Set, set, StringComparison.Ordinal));
            SchemaObjectShape[] objects = label.SchemaId is { } schemaId
                ?
                [
                    .. rows.Where(row => row.SchemaId == schemaId)
                        .GroupBy(row => (row.Name, row.Type))
                        .Select(group => new SchemaObjectShape(
                            group.Key.Name,
                            group.Key.Type,
                            group.Where(row => row.Part is not null)
                                .Select(row => KeyValuePair.Create(row.Part!, row.Value!)))),
                ]
                : [];
            return new SchemaShape(
                set,
                objects,
                Discrepancies(
                    set, label.SchemaId is null ? null : label.SchemaName, label.Objects, label.Columns, objects));
        })];
    }

    /// <summary>
    /// Lists what is wrong with a schema as a whole: it is missing, its name is spelled differently from the set's
    /// (a case-insensitive catalog resolves <c>[Placement]</c> for <c>placement</c>), or the catalog lists more objects
    /// or columns than the read produced, so some row could not be resolved into the shape. Verification reports a
    /// missing registered schema as <see cref="PlacementSchemaFailure.MetadataNotVisible"/> before it reads the shape,
    /// so the missing line is a backstop there.
    /// </summary>
    /// <param name="set">The set name the schema was requested by.</param>
    /// <param name="schemaName">
    /// The schema's name as the catalog spells it; <see langword="null"/> when not found.
    /// </param>
    /// <param name="catalogObjects">The objects the catalog lists in the schema, as the shape counts them.</param>
    /// <param name="catalogColumns">The columns the catalog lists on those objects.</param>
    /// <param name="objects">The objects the read produced for the schema.</param>
    /// <returns>One line per discrepancy, in the format of <see cref="SchemaShape.Differences"/>.</returns>
    internal static IEnumerable<string> Discrepancies(
        string set,
        string? schemaName,
        int catalogObjects,
        int catalogColumns,
        IReadOnlyCollection<SchemaObjectShape> objects)
    {
        if (schemaName is null)
        {
            yield return $"[{set}] (SCHEMA): expected, not found";
            yield break;
        }

        if (!string.Equals(schemaName, set, StringComparison.Ordinal))
        {
            yield return $"[{set}] (SCHEMA) name: expected '{set}', found '{schemaName}'";
        }

        var shapeObjects = objects.Count(o => !string.Equals(o.Type, "TYPE", StringComparison.Ordinal));
        if (shapeObjects != catalogObjects)
        {
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"[{set}] (SCHEMA) object count: the catalog lists {catalogObjects}, the shape holds {shapeObjects}");
        }

        var shapeColumns =
            objects.Sum(o => o.Parts.Keys.Count(key => key.StartsWith("column [", StringComparison.Ordinal)));
        if (shapeColumns != catalogColumns)
        {
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"[{set}] (SCHEMA) column count: the catalog lists {catalogColumns}, the shape holds {shapeColumns}");
        }
    }

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The text is a constant; the schema list is a parameter.")]
    private static SqlCommand Command(SqlConnection connection) => new(ShapeQuery, connection);
}
