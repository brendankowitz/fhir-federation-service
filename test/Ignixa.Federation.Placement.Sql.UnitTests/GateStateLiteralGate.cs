using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The build gate that keeps every migration script from opening the activation gate (vNext A3.4a): any value a script
/// assigns or inserts into a column named <c>GateState</c> must be the literal <c>'Closed'</c>. A3.4a has no reopen, and
/// <c>CK_Activation_Open</c> refuses an <c>'Open'</c> row without a live approval anyway; this gate keeps a script from
/// trying, at build time. A3.4c adds one named exception for its reopen procedure; there is none yet.
/// </summary>
/// <remarks>
/// <para>
/// Unlike <see cref="TransactionControlGate"/>, it walks every body: procedures, triggers and functions, at top level and
/// inside an <c>EXEC</c> or <c>sp_executesql</c> literal, which it parses and checks recursively. A column is matched by
/// its last name part, compared ignoring case, on whatever table, alias, table variable or common table expression the
/// statement names, so <c>UPDATE a SET a.GateState = …</c> is checked like the table's own name. The checked writes are:
/// </para>
/// <list type="bullet">
/// <item><c>UPDATE … SET</c> and a <c>MERGE</c>'s <c>UPDATE SET</c>, including <c>SET @v = GateState = …</c> and compound
/// assignment;</item>
/// <item><c>INSERT</c> with <c>VALUES</c> (every row) or a single <c>SELECT</c> list, and a <c>MERGE</c>'s
/// <c>INSERT</c>;</item>
/// <item><c>OUTPUT … INTO</c> a column list naming <c>GateState</c>;</item>
/// <item>a column <c>DEFAULT</c>, inline, named or added with <c>ADD CONSTRAINT … FOR</c>, and a computed
/// <c>GateState</c>.</item>
/// </list>
/// <para>
/// A value passes only when it is the string literal <c>'Closed'</c> (or <c>N'Closed'</c>), exactly, optionally in
/// parentheses. Anything else is refused because the gate cannot resolve it: a variable or parameter, an expression,
/// <c>DEFAULT</c>, a <c>SELECT *</c>, a <c>UNION</c>, <c>INSERT … EXEC</c>, and any projection feeding <c>GateState</c>
/// that holds a wildcard (<c>*</c> or <c>t.*</c>, in <c>INSERT … SELECT</c> or <c>OUTPUT … INTO</c>, a <c>MERGE</c>'s
/// included), since its physical positions are not expanded column ordinals. So are writes the gate cannot see into: an
/// <c>INSERT</c> or <c>OUTPUT … INTO</c> with no column list (except <c>DEFAULT VALUES</c>, whose defaults are checked),
/// dynamic SQL that is not a single literal (<c>EXEC (@s)</c>, a concatenation, <c>sp_executesql</c> of a variable,
/// and the procedures that run a string or a prepared statement, <c>sp_execute</c> and <c>sp_cursorexecute</c>
/// included, under any schema), a procedure it cannot resolve to a schema-qualified name in this database
/// (<c>EXEC @proc</c>, an unqualified name, or one with a database or server part), every <c>sys</c> procedure but an
/// unqualified or <c>sys</c>-qualified literal <c>sp_executesql</c>, any <c>SELECT … INTO</c>, <c>BULK INSERT</c> and
/// <c>OPENROWSET(BULK …)</c>. No shipped script needs any of these.
/// </para>
/// <para>
/// Known limits: a <c>GateState</c> renamed through a view, a common table expression's column list or a derived table's
/// alias is not followed, nor is a procedure created outside the migrations. The column-level grants and
/// <c>CK_Activation_Open</c> are the guards there.
/// </para>
/// </remarks>
internal static class GateStateLiteralGate
{
    /// <summary>Checks one script and returns its violations, each naming the statement and its line; empty when it passes.</summary>
    public static IReadOnlyList<string> Check(string sql)
    {
        var parser = new TSql180Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);
        TSqlFragment script = parser.Parse(reader, out IList<ParseError> errors);
        if (errors.Count > 0)
        {
            return
            [
                .. errors.Select(error => string.Create(
                    CultureInfo.InvariantCulture,
                    $"line {error.Line}, column {error.Column}: parse error {error.Number}: {error.Message}")),
            ];
        }

        var visitor = new Visitor();
        script.Accept(visitor);
        return visitor.Violations;
    }

    private sealed class Visitor : TSqlFragmentVisitor
    {
        private const string Column = "GateState";

        private const string OnlyClosed =
            "only the literal 'Closed' may be written to GateState, and the gate cannot resolve this value to it";

        private const string NoColumnList = "the gate cannot tell which value it writes to GateState without a column list";

        private const string Unreadable = "the gate cannot see whether the string it runs writes GateState";

        private const string Wildcard =
            "a wildcard expands to columns the gate cannot count, so it cannot tell which value lands in GateState";

        private const string Unresolved =
            "the gate resolves only a schema-qualified procedure in this database, whose body a migration script defines";

        private const string SystemProcedure =
            "a system procedure's effect on GateState is not inspected; only a literal sp_executesql is followed";

        private const string Unseen =
            "it writes rows whose columns and values the gate cannot see, so it cannot tell whether one is GateState";

        // System procedures that run a string or a prepared statement the gate cannot follow, by base name under any
        // schema: the prepare and cursor families and sp_sqlexec. sp_executesql is followed instead, when its statement
        // is a literal.
        private static readonly HashSet<string> StringRunners = new(StringComparer.OrdinalIgnoreCase)
        {
            "sp_sqlexec", "sp_prepare", "sp_prepexec", "sp_execute",
            "sp_cursoropen", "sp_cursorprepare", "sp_cursorprepexec", "sp_cursorexecute",
        };

        public List<string> Violations { get; } = [];

        // SELECT … INTO creates or fills a table from a projection the gate does not map to columns; no shipped script
        // uses it, so every form is refused, procedure bodies included.
        public override void Visit(SelectStatement node)
        {
            if (node.Into is not null)
            {
                Refuse(node, "SELECT INTO", Unseen);
            }
        }

        public override void Visit(BulkInsertStatement node) => Refuse(node, "BULK INSERT", Unseen);

        public override void Visit(BulkOpenRowset node) => Refuse(node, "OPENROWSET(BULK …)", Unseen);

        // UPDATE … SET and a MERGE's UPDATE SET, through any table name or alias.
        public override void Visit(AssignmentSetClause node)
        {
            if (node.Column is not null && IsGateState(node.Column)
                && (node.AssignmentKind != AssignmentKind.Equals || !IsClosed(node.NewValue)))
            {
                Refuse(node, "UPDATE SET " + Column, OnlyClosed);
            }
        }

        public override void Visit(InsertSpecification node) => CheckInsert(node, "INSERT", node.Columns, node.InsertSource);

        public override void Visit(InsertMergeAction node) => CheckInsert(node, "MERGE INSERT", node.Columns, node.Source);

        public override void Visit(OutputIntoClause node)
        {
            if (node.IntoTableColumns.Count == 0)
            {
                Refuse(node, "OUTPUT INTO with no column list", NoColumnList);
                return;
            }

            if (GateStateIndexes(node.IntoTableColumns).Any() && node.SelectColumns.Any(column => column is SelectStarExpression))
            {
                Refuse(node, "OUTPUT INTO " + Column + " from a wildcard projection", Wildcard);
                return;
            }

            foreach (int index in GateStateIndexes(node.IntoTableColumns))
            {
                if (!(index < node.SelectColumns.Count && node.SelectColumns[index] is SelectScalarExpression scalar && IsClosed(scalar.Expression)))
                {
                    Refuse(node, "OUTPUT INTO " + Column, OnlyClosed);
                }
            }
        }

        // A column's inline DEFAULT, named or not, and a computed GateState. Covers CREATE TABLE, ALTER TABLE ADD, table
        // variables and table types.
        public override void Visit(ColumnDefinition node)
        {
            if (!IsGateState(node.ColumnIdentifier))
            {
                return;
            }

            if (node.DefaultConstraint is { } constraint && !IsClosed(constraint.Expression))
            {
                Refuse(node, "DEFAULT for " + Column, OnlyClosed);
            }

            if (node.ComputedColumnExpression is { } computed && !IsClosed(computed))
            {
                Refuse(node, "computed " + Column, OnlyClosed);
            }
        }

        // A table-level DEFAULT … FOR GateState; an inline default has no Column and is checked with its column above.
        public override void Visit(DefaultConstraintDefinition node)
        {
            if (node.Column is not null && IsGateState(node.Column) && !IsClosed(node.Expression))
            {
                Refuse(node, "DEFAULT for " + Column, OnlyClosed);
            }
        }

        // Dynamic SQL is followed when it is a single literal and refused otherwise. sp_executesql is followed only
        // unqualified or sys-qualified with no database or server part. Every other system or unqualified procedure is
        // refused, and so is a procedure that runs a string or a prepared statement under any schema. A call to any other
        // procedure is allowed only by a schema-qualified name in this database, since every migration-defined procedure's
        // body is checked in its own script; a procedure named by a variable or another database's is refused, as is any
        // executable form the gate does not recognise. No shipped script calls a system procedure, so none is allowed.
        public override void Visit(ExecuteSpecification node)
        {
            switch (node.ExecutableEntity)
            {
                case ExecutableStringList list:
                    CheckLiteral(node, list.Strings is [StringLiteral literal] ? literal : null, "EXEC (…)");
                    break;
                case ExecutableProcedureReference { ProcedureReference.ProcedureVariable: not null }:
                    Refuse(node, "EXEC of a procedure named by a variable", Unresolved);
                    break;
                case ExecutableProcedureReference { ProcedureReference.ProcedureReference.Name: { BaseIdentifier.Value: { } name } procedureName } procedure:
                    string called = "EXEC of procedure " + string.Join('.', procedureName.Identifiers.Select(identifier => identifier.Value));
                    bool local = procedureName.DatabaseIdentifier is null && procedureName.ServerIdentifier is null;
                    bool system = procedureName.SchemaIdentifier is null
                        || string.Equals(procedureName.SchemaIdentifier.Value, "sys", StringComparison.OrdinalIgnoreCase);
                    if (StringRunners.Contains(name))
                    {
                        Refuse(node, "dynamic SQL through " + name, Unreadable);
                    }
                    else if (!local)
                    {
                        Refuse(node, called, Unresolved);
                    }
                    else if (system && string.Equals(name, "sp_executesql", StringComparison.OrdinalIgnoreCase))
                    {
                        ExecuteParameter? statement = procedure.Parameters.FirstOrDefault(parameter =>
                            string.Equals(parameter.Variable?.Name, "@stmt", StringComparison.OrdinalIgnoreCase))
                            ?? procedure.Parameters.FirstOrDefault(parameter => parameter.Variable is null);
                        CheckLiteral(node, statement?.ParameterValue as StringLiteral, "sp_executesql");
                    }
                    else if (system)
                    {
                        Refuse(node, called, procedureName.SchemaIdentifier is null ? Unresolved : SystemProcedure);
                    }

                    break;
                default:
                    Refuse(node, "EXEC of " + node.ExecutableEntity?.GetType().Name, Unresolved);
                    break;
            }
        }

        private void CheckInsert(TSqlFragment node, string label, IList<ColumnReferenceExpression> columns, InsertSource? source)
        {
            if (columns.Count == 0)
            {
                if (source is not ValuesInsertSource { IsDefaultValues: true })
                {
                    Refuse(node, label + " with no column list", NoColumnList);
                }

                return;
            }

            if (GateStateIndexes(columns).Any()
                && source is SelectInsertSource { Select: QuerySpecification projection }
                && projection.SelectElements.Any(element => element is SelectStarExpression))
            {
                Refuse(node, label + " into " + Column + " from a wildcard projection", Wildcard);
                return;
            }

            foreach (int index in GateStateIndexes(columns))
            {
                bool closed = source switch
                {
                    ValuesInsertSource values => values.RowValues.All(row => index < row.ColumnValues.Count && IsClosed(row.ColumnValues[index])),
                    SelectInsertSource { Select: QuerySpecification query } =>
                        index < query.SelectElements.Count && query.SelectElements[index] is SelectScalarExpression scalar && IsClosed(scalar.Expression),
                    _ => false,
                };
                if (!closed)
                {
                    Refuse(node, label + " into " + Column, OnlyClosed);
                }
            }
        }

        private void CheckLiteral(TSqlFragment node, StringLiteral? literal, string form)
        {
            if (literal is null)
            {
                Refuse(node, "dynamic SQL in " + form + " that is not a single string literal", Unreadable);
                return;
            }

            string at = string.Create(CultureInfo.InvariantCulture, $"in the {form} string at line {node.StartLine}, ");
            Violations.AddRange(Check(literal.Value).Select(violation => at + violation));
        }

        private static IEnumerable<int> GateStateIndexes(IList<ColumnReferenceExpression> columns) =>
            Enumerable.Range(0, columns.Count).Where(index => IsGateState(columns[index]));

        private static bool IsGateState(ColumnReferenceExpression column) =>
            column.MultiPartIdentifier?.Identifiers is { Count: > 0 } parts && IsGateState(parts[^1]);

        private static bool IsGateState(Identifier identifier) =>
            string.Equals(identifier.Value, Column, StringComparison.OrdinalIgnoreCase);

        // The literal 'Closed' or N'Closed', exactly, in any number of parentheses.
        private static bool IsClosed(ScalarExpression? value)
        {
            while (value is ParenthesisExpression parenthesis)
            {
                value = parenthesis.Expression;
            }

            return value is StringLiteral { Value: "Closed" };
        }

        private void Refuse(TSqlFragment node, string statement, string reason) =>
            Violations.Add(string.Create(CultureInfo.InvariantCulture, $"line {node.StartLine}: {statement}: {reason}."));
    }
}
