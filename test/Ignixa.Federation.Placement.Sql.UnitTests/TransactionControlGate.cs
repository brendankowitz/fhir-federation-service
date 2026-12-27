using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The build gate for migration scripts: parses a script with the newest T-SQL parser and lists every statement that
/// would take the runner's transaction, session or applock out of its hands. The runner wraps each script in its own
/// transaction under <c>SET XACT_ABORT ON</c>, holding a session applock; a script that commits, rolls back or begins a
/// transaction, changes database, turns those settings off or releases the lock can leave work committed without a
/// history row, which the runner can detect afterwards but never undo.
/// </summary>
/// <remarks>
/// <para>
/// Refused anywhere outside a procedure body, including inside <c>IF</c>, <c>WHILE</c>, <c>BEGIN…END</c> and
/// <c>TRY…CATCH</c>: <c>BEGIN [DISTRIBUTED] TRAN[SACTION]</c>, <c>COMMIT</c>, <c>ROLLBACK</c> and <c>SAVE TRAN</c> in
/// every form, <c>USE</c>, <c>SET XACT_ABORT</c>, <c>SET IMPLICIT_TRANSACTIONS</c>, and <c>EXEC</c> of
/// <c>sp_releaseapplock</c> under any schema, quoting or case. A script that does not parse is refused too.
/// </para>
/// <para>
/// Dynamic SQL is checked by the same rules: <c>EXEC('…')</c> and <c>sp_executesql N'…'</c> are parsed and checked
/// recursively when the string is a single literal. Any other string (a variable, a concatenation) and a procedure
/// named by a variable are refused, because the gate cannot see what they run.
/// </para>
/// <para>
/// A <c>CREATE</c>, <c>ALTER</c> or <c>CREATE OR ALTER PROCEDURE</c> body is exempt and not walked: creating the
/// procedure does not run it, and a ledger procedure must manage its own transaction when it is called. The exemption
/// applies equally to a procedure created inside an <c>EXEC</c> literal. Trigger and function bodies get no exemption:
/// a trigger fires inside the transaction of the statement that fired it, including a later migration script's, so its
/// <c>COMMIT</c> or <c>ROLLBACK</c> would end that transaction; T-SQL functions cannot contain these statements at all.
/// </para>
/// <para>
/// The gate does not follow calls: a script that executes a procedure runs that procedure's body at the top level of the
/// migration. The runner's post-script session check is the second line for that and for anything else this misses.
/// </para>
/// </remarks>
internal static class TransactionControlGate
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
        private const string RunnerOwnsTransaction = "the runner owns the script's transaction";

        public List<string> Violations { get; } = [];

        // Creating a procedure does not run its body, so the body is not walked.
        public override void ExplicitVisit(CreateProcedureStatement node)
        {
        }

        public override void ExplicitVisit(AlterProcedureStatement node)
        {
        }

        public override void ExplicitVisit(CreateOrAlterProcedureStatement node)
        {
        }

        public override void Visit(BeginTransactionStatement node) =>
            Refuse(node, node.Distributed ? "BEGIN DISTRIBUTED TRANSACTION" : "BEGIN TRANSACTION", RunnerOwnsTransaction);

        public override void Visit(CommitTransactionStatement node) => Refuse(node, "COMMIT", RunnerOwnsTransaction);

        public override void Visit(RollbackTransactionStatement node) => Refuse(node, "ROLLBACK", RunnerOwnsTransaction);

        public override void Visit(SaveTransactionStatement node) => Refuse(node, "SAVE TRANSACTION", RunnerOwnsTransaction);

        public override void Visit(UseStatement node) => Refuse(node, "USE", "the runner owns the session's database");

        public override void Visit(PredicateSetStatement node)
        {
            if (node.Options.HasFlag(SetOptions.XactAbort))
            {
                Refuse(node, "SET XACT_ABORT", "the runner sets XACT_ABORT ON so any error dooms the script's transaction");
            }

            if (node.Options.HasFlag(SetOptions.ImplicitTransactions))
            {
                Refuse(node, "SET IMPLICIT_TRANSACTIONS", RunnerOwnsTransaction);
            }
        }

        // ExecuteSpecification, not ExecuteStatement, so INSERT … EXEC is covered too.
        public override void Visit(ExecuteSpecification node)
        {
            switch (node.ExecutableEntity)
            {
                case ExecutableStringList list:
                    CheckLiteral(node, list.Strings is [StringLiteral literal] ? literal : null, "EXEC (…)");
                    break;
                case ExecutableProcedureReference { ProcedureReference.ProcedureVariable: not null }:
                    Refuse(node, "EXEC of a procedure named by a variable", "the gate cannot see which procedure runs");
                    break;
                case ExecutableProcedureReference procedure:
                    CheckProcedure(node, procedure);
                    break;
            }
        }

        private void CheckProcedure(ExecuteSpecification node, ExecutableProcedureReference procedure)
        {
            string? name = procedure.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value;
            if (string.Equals(name, "sp_releaseapplock", StringComparison.OrdinalIgnoreCase))
            {
                Refuse(node, "EXEC sp_releaseapplock", "the runner holds the migration applock for the whole run");
            }
            else if (string.Equals(name, "sp_executesql", StringComparison.OrdinalIgnoreCase))
            {
                // The statement is the first parameter, by position or as @stmt.
                ExecuteParameter? statement = procedure.Parameters.FirstOrDefault(parameter =>
                    string.Equals(parameter.Variable?.Name, "@stmt", StringComparison.OrdinalIgnoreCase))
                    ?? procedure.Parameters.FirstOrDefault(parameter => parameter.Variable is null);
                CheckLiteral(node, statement?.ParameterValue as StringLiteral, "sp_executesql");
            }
        }

        private void CheckLiteral(TSqlFragment node, StringLiteral? literal, string form)
        {
            if (literal is null)
            {
                Refuse(node, form, "its statement is not a single string literal, so the gate cannot check what it runs");
                return;
            }

            string at = string.Create(CultureInfo.InvariantCulture, $"in the {form} string at line {node.StartLine}, ");
            Violations.AddRange(Check(literal.Value).Select(violation => at + violation));
        }

        private void Refuse(TSqlFragment node, string statement, string reason) =>
            Violations.Add(string.Create(CultureInfo.InvariantCulture, $"line {node.StartLine}: {statement}: {reason}."));
    }
}
