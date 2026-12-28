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
/// included), since its physical positions are not expanded column ordinals. An <c>INSERT</c> or <c>OUTPUT … INTO</c>
/// with no column list is refused too (except <c>DEFAULT VALUES</c>, whose defaults are checked).
/// </para>
/// <para>
/// What may run or write is an allow-list, so an unknown form fails by default:
/// </para>
/// <list type="bullet">
/// <item><c>EXEC</c> of a procedure only when it is schema-qualified in one of our sets (<c>control</c>,
/// <c>ledger</c>, <c>unit</c>, <c>placement</c>), with no database or server part, since every such procedure's body is
/// a migration script this gate checks; <c>EXEC</c> of one string literal and <c>sp_executesql</c> (unqualified or
/// <c>sys</c>-qualified) with one literal statement, both parsed and checked recursively. Every other call is refused:
/// a procedure named by a variable, an unqualified or foreign-schema name, any other <c>sys</c> procedure, and any
/// database- or server-qualified name;</item>
/// <item>data written only by the forms the gate inspects: <c>INSERT</c> (<c>VALUES</c>, <c>SELECT</c> or <c>EXEC</c>
/// source), <c>UPDATE</c> and <c>MERGE</c> with plain assignments, <c>DELETE</c>, and <c>OUTPUT … INTO</c>, each into a
/// named table or a table variable. Everything else that writes rows is refused: <c>SELECT … INTO</c>,
/// <c>BULK INSERT</c>, <c>OPENROWSET(BULK …)</c>, an <c>UPDATE</c> through a method call (<c>.WRITE</c>), any other
/// insert source, and a write to a rowset function or any other target. Ordinary reads are allowed.</item>
/// </list>
/// <para>
/// It guards against our own mistakes in reviewed scripts, not against an attacker: anyone who can ship a migration
/// already holds <c>db_owner</c>. A form it misses is a follow-up issue, not a reason to widen the allow-list.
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
            "the gate follows only a procedure schema-qualified in our sets (control, ledger, unit, placement) in this database, or a literal sp_executesql";

        private const string Unseen =
            "it writes rows in a form the gate does not inspect, so it cannot tell whether one is GateState";

        // The schemas our migration sets own: a procedure in one of them is defined by a migration script this gate checks.
        private static readonly HashSet<string> OwnSchemas = new(StringComparer.OrdinalIgnoreCase) { "control", "ledger", "unit", "placement" };

        public List<string> Violations { get; } = [];

        // SELECT … INTO creates or fills a table from a projection the gate does not map to columns.
        public override void Visit(SelectStatement node)
        {
            if (node.Into is not null)
            {
                Refuse(node, "SELECT INTO", Unseen);
            }
        }

        public override void Visit(BulkInsertStatement node) => Refuse(node, "BULK INSERT", Unseen);

        public override void Visit(BulkOpenRowset node) => Refuse(node, "OPENROWSET(BULK …)", Unseen);

        // UPDATE … SET column.WRITE(…) and other method-call assignments.
        public override void Visit(FunctionCallSetClause node) => Refuse(node, "UPDATE SET by a method call", Unseen);

        // INSERT, UPDATE, DELETE and MERGE write only into a named table (or an alias or common table expression of one)
        // or a table variable.
        public override void Visit(DataModificationSpecification node)
        {
            if (node.Target is not (NamedTableReference or VariableTableReference))
            {
                Refuse(node, "write to a " + node.Target?.GetType().Name, Unseen);
            }
        }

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
            if (node.IntoTable is not (NamedTableReference or VariableTableReference))
            {
                Refuse(node, "OUTPUT INTO a " + node.IntoTable?.GetType().Name, Unseen);
                return;
            }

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

        // EXEC is an allow-list: one string literal, sp_executesql (unqualified or sys-qualified) with one literal
        // statement, both checked recursively, or a procedure schema-qualified in one of our sets with no database or
        // server part, whose body is a migration script this gate checks. Everything else is refused.
        public override void Visit(ExecuteSpecification node)
        {
            switch (node.ExecutableEntity)
            {
                case ExecutableStringList list:
                    CheckLiteral(node, list.Strings is [StringLiteral literal] ? literal : null, "EXEC (…)");
                    break;
                case ExecutableProcedureReference { ProcedureReference.ProcedureReference.Name: { BaseIdentifier.Value: { } name } procedureName } procedure
                    when procedureName.DatabaseIdentifier is null && procedureName.ServerIdentifier is null:
                    string? schema = procedureName.SchemaIdentifier?.Value;
                    if (schema is not null && OwnSchemas.Contains(schema))
                    {
                        break;
                    }

                    if ((schema is null || string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase))
                        && string.Equals(name, "sp_executesql", StringComparison.OrdinalIgnoreCase))
                    {
                        ExecuteParameter? statement = procedure.Parameters.FirstOrDefault(parameter =>
                            string.Equals(parameter.Variable?.Name, "@stmt", StringComparison.OrdinalIgnoreCase))
                            ?? procedure.Parameters.FirstOrDefault(parameter => parameter.Variable is null);
                        CheckLiteral(node, statement?.ParameterValue as StringLiteral, "sp_executesql");
                        break;
                    }

                    Refuse(node, Called(procedureName), Unresolved);
                    break;
                case ExecutableProcedureReference { ProcedureReference.ProcedureReference.Name: { } procedureName }:
                    Refuse(node, Called(procedureName), Unresolved);
                    break;
                case ExecutableProcedureReference { ProcedureReference.ProcedureVariable: not null }:
                    Refuse(node, "EXEC of a procedure named by a variable", Unresolved);
                    break;
                default:
                    Refuse(node, "EXEC of " + node.ExecutableEntity?.GetType().Name, Unresolved);
                    break;
            }
        }

        private static string Called(SchemaObjectName name) =>
            "EXEC of procedure " + string.Join('.', name.Identifiers.Select(identifier => identifier.Value));

        private void CheckInsert(TSqlFragment node, string label, IList<ColumnReferenceExpression> columns, InsertSource? source)
        {
            if (source is not (ValuesInsertSource or SelectInsertSource or ExecuteInsertSource))
            {
                Refuse(node, label + " from a " + source?.GetType().Name, Unseen);
                return;
            }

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
