using System.Collections.Frozen;
using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The build gate for migration scripts: parses a script with the newest T-SQL parser and lists every statement that
/// would take the runner's transaction, session or applock out of its hands, or run code the gate cannot see. The
/// runner wraps each script in its own transaction under <c>SET XACT_ABORT ON</c>, holding a session applock; a script
/// that commits, rolls back or begins a transaction, changes database, turns those settings off or releases the lock,
/// directly or through a procedure or trigger, can leave work committed without a history row, which the runner can
/// detect afterwards but never undo.
/// </summary>
/// <remarks>
/// <para>
/// Refused anywhere outside a procedure body, including inside <c>IF</c>, <c>WHILE</c>, <c>BEGIN…END</c> and
/// <c>TRY…CATCH</c>: <c>BEGIN [DISTRIBUTED] TRAN[SACTION]</c>, <c>COMMIT</c>, <c>ROLLBACK</c> and <c>SAVE TRAN</c> in
/// every form, <c>USE</c>, every session SET statement and <c>EXECUTE AS</c>/<c>REVERT</c>, and every procedure call. A
/// script that does not parse is refused too.
/// </para>
/// <para>
/// A session setting or security context outlives the script, so it would change the runner's own statements after
/// it: <c>SET XACT_ABORT</c>, <c>SET IMPLICIT_TRANSACTIONS</c>, <c>SET ANSI_DEFAULTS</c> (which sets implicit
/// transactions with it) and <c>SET LOCK_TIMEOUT</c> undo what the runner set, <c>SET ROWCOUNT</c> would truncate its
/// metadata checks, and <c>EXECUTE AS</c>, <c>REVERT</c> or <c>SETUSER</c> would run them as another principal. Rather
/// than judge options one by one, the gate refuses the whole class (every session SET statement, <c>SETUSER</c>,
/// <c>EXECUTE AS</c> and <c>REVERT</c>) at top level and inside an <c>EXEC</c> literal, outside procedure bodies,
/// labelling each by its keyword and each option of a multi-option SET separately. The exceptions are
/// <c>SET @variable</c>, which assigns a local variable, and the labels on
/// <see cref="Visitor.AllowedSessionSettings"/>, each listed with why it cannot affect the runner. ScriptDom has no
/// common base for SET statements, so a unit test enumerates its statement types by name and base type (every concrete
/// type named <c>Set…</c>, every <c>SetOnOffStatement</c> subtype, and <c>ExecuteAsStatement</c> and
/// <c>RevertStatement</c>) and fails when a parser upgrade adds one there that the gate neither refuses under its label
/// nor allows. A session statement type named otherwise would not be found.
/// </para>
/// <para>
/// A procedure call runs a body the gate never sees inside the runner's transaction, including one an earlier
/// migration created, so every call is refused: <c>EXEC</c> or <c>EXECUTE</c> of a named procedure under any schema,
/// quoting or case, a bare procedure name as a batch's first statement, <c>EXEC @variable</c>, <c>EXEC @r = …</c> and
/// <c>INSERT … EXEC</c>. The only exceptions are <c>sp_executesql</c> (below) and the system procedures on
/// <see cref="Visitor.AllowedSystemProcedures"/>, each listed with why it cannot touch the transaction; both match
/// only an unqualified or <c>sys</c>-qualified name with no database or server part, so a user procedure of the same
/// name in another schema, or a database- or server-qualified name, is still a call. Any executable form the parser
/// adds later is refused until the gate is taught it. Triggers are refused the same way: <c>CREATE</c>, <c>ALTER</c> and <c>CREATE OR ALTER TRIGGER</c> at any
/// scope (a table, <c>ON DATABASE</c>, <c>ON ALL SERVER</c>), <c>ENABLE TRIGGER</c> and
/// <c>ALTER TABLE … ENABLE TRIGGER</c>, because a trigger runs its body inside the transaction of whatever statement
/// fires it, including a later migration's. A trigger that exists outside the migrations is out of the gate's reach;
/// the runner's runtime checks are the second line for it.
/// </para>
/// <para>
/// Dynamic SQL is checked by the same rules: <c>EXEC('…')</c> and <c>sp_executesql N'…'</c> are parsed and checked
/// recursively when the string is a single literal. Any other string (a variable, a concatenation) is refused, because
/// the gate cannot see what it runs. <c>sp_releaseapplock</c> and the other system procedures that run a string or a
/// prepared statement (<c>sp_sqlexec</c>, <c>sp_prepare</c>, <c>sp_prepexec</c>, <c>sp_execute</c>,
/// <c>sp_cursoropen</c>, <c>sp_cursorprepare</c>, <c>sp_cursorprepexec</c>, <c>sp_cursorexecute</c>) are refused as
/// calls with a specific reason, and so is <c>CREATE SYNONYM</c> for any of them or for <c>sp_executesql</c>; a call
/// through any synonym is refused as a call anyway, so this only names the mistake earlier.
/// </para>
/// <para>
/// A <c>CREATE</c>, <c>ALTER</c> or <c>CREATE OR ALTER PROCEDURE</c> body is exempt and not walked: creating the
/// procedure does not run it, and a ledger procedure must manage its own transaction when it is called. The exemption
/// applies equally to a procedure created inside an <c>EXEC</c> literal, and calls inside the body are not refused,
/// since the definition alone runs nothing: the refusal falls on the script that calls it, so
/// <c>EXEC(N'CREATE PROCEDURE [demo].[P] AS COMMIT;'); EXEC [demo].[P];</c> is refused at the call. A trigger body is
/// still walked after the trigger itself is refused, so a <c>COMMIT</c> in it is reported too; T-SQL functions cannot
/// contain these statements at all.
/// </para>
/// <para>
/// The gate is the first line; the runner's runtime checks are the second, for what the gate cannot see (a procedure
/// or trigger from outside the migrations). A procedure call that changes the transaction count raises SQL Server error
/// 266, which the runner converts to <c>ScriptChangedSession</c>. A trigger that does raises error 3609 and aborts the
/// batch, which the runner does not convert: it surfaces as a plain <c>SqlException</c>. A procedure or trigger that
/// keeps the count (a <c>COMMIT</c> followed by <c>BEGIN TRAN</c>) reaches the post-script check, which sees the
/// changed <c>CURRENT_TRANSACTION_ID()</c>. In every case the work may already be committed, which is why the gate
/// refuses calls and triggers.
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

        private const string RunsAString = "it runs a string or prepared statement the gate cannot check";

        private const string RunsUncheckedCode =
            "the gate does not check the called procedure's body, which would run inside the runner's transaction";

        private const string SessionOutlivesScript =
            "a session setting outlives the script and changes the runner's own statements, such as its metadata checks";

        private const string SwitchesPrincipal =
            "the security context outlives the script, so the runner's own statements would run as another principal";

        private const string FiresInsideTransactions =
            "a trigger runs inside the transaction of the statement that fires it, including a later migration's";

        // System procedures a script may call, by name with why it cannot affect the runner's transaction, session or
        // applock. Empty: no shipped script calls one. Add an entry only for a script that needs it.
        private static readonly FrozenDictionary<string, string> AllowedSystemProcedures =
            FrozenDictionary<string, string>.Empty;

        // Refused under any schema, quoting or case, by canonical name with a more specific reason than any other call.
        // sp_executesql is checked instead, because the gate can follow its literal statement; the others run a string
        // or a prepared handle it cannot follow.
        private static readonly FrozenDictionary<string, (string Name, string Reason)> RefusedProcedures =
            new (string Name, string Reason)[]
            {
                ("sp_releaseapplock", "the runner holds the migration applock for the whole run"),
                ("sp_sqlexec", RunsAString),
                ("sp_prepare", RunsAString),
                ("sp_prepexec", RunsAString),
                ("sp_execute", RunsAString),
                ("sp_cursoropen", RunsAString),
                ("sp_cursorprepare", RunsAString),
                ("sp_cursorprepexec", RunsAString),
                ("sp_cursorexecute", RunsAString),
            }.ToFrozenDictionary(procedure => procedure.Name, StringComparer.OrdinalIgnoreCase);

        // Session settings a script may change, by statement label (for example "SET NOCOUNT") with why it cannot
        // change the runner's transaction or its own later statements. Empty: no shipped script sets one. Add an entry
        // only for a script that needs it.
        private static readonly FrozenDictionary<string, string> AllowedSessionSettings =
            FrozenDictionary<string, string>.Empty;

        // Settings with a more specific reason than SessionOutlivesScript.
        private static readonly FrozenDictionary<string, string> SessionSettingReasons = new Dictionary<string, string>
        {
            ["SET XACT_ABORT"] = "the runner sets XACT_ABORT ON so any error dooms the script's transaction",
            ["SET IMPLICIT_TRANSACTIONS"] = RunnerOwnsTransaction,

            // ANSI_DEFAULTS ON sets IMPLICIT_TRANSACTIONS ON with it.
            ["SET ANSI_DEFAULTS"] = RunnerOwnsTransaction,
            ["SET LOCK_TIMEOUT"] = "the runner sets the statement lock timeout from its options",
            ["EXECUTE AS"] = SwitchesPrincipal,
            ["REVERT"] = SwitchesPrincipal,
            ["SETUSER"] = SwitchesPrincipal,
        }.ToFrozenDictionary(StringComparer.Ordinal);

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

        // Every session SET statement. ScriptDom has no common base for them; the unit tests enumerate its statement
        // types so a parser upgrade cannot add one that passes unseen. SET @variable is a SetVariableStatement and is
        // not visited here.
        public override void Visit(SetOnOffStatement node)
        {
            // Name each option, so allowing one cannot let another in the same statement through: a predicate SET's
            // options are the identifiers between SET and ON or OFF. Other forms (STATISTICS, OFFSETS, IDENTITY_INSERT)
            // are named by the keyword after SET.
            if (node is PredicateSetStatement)
            {
                bool named = false;
                for (int index = node.FirstTokenIndex + 1; index <= node.LastTokenIndex; index++)
                {
                    TSqlParserToken token = node.ScriptTokenStream[index];
                    if (token.TokenType == TSqlTokenType.Identifier)
                    {
                        RefuseSetting(node, "SET " + token.Text.ToUpperInvariant());
                        named = true;
                    }
                }

                // An option the tokenizer reads as a keyword is still refused, under the statement's own label.
                if (named)
                {
                    return;
                }
            }

            RefuseSetting(node, "SET " + SignificantToken(node.ScriptTokenStream, node.FirstTokenIndex + 1, 1));
        }

        public override void Visit(SetCommandStatement node)
        {
            // A command's fragment covers only its value, so the option is the significant token before it.
            foreach (SetCommand command in node.Commands)
            {
                RefuseSetting(node, "SET " + SignificantToken(node.ScriptTokenStream, command.FirstTokenIndex - 1, -1));
            }
        }

        public override void Visit(SetRowCountStatement node) => RefuseSetting(node, "SET ROWCOUNT");

        public override void Visit(SetTextSizeStatement node) => RefuseSetting(node, "SET TEXTSIZE");

        public override void Visit(SetTransactionIsolationLevelStatement node) =>
            RefuseSetting(node, "SET TRANSACTION ISOLATION LEVEL");

        public override void Visit(SetErrorLevelStatement node) => RefuseSetting(node, "SET ERRLVL");

        public override void Visit(SetUserStatement node) => RefuseSetting(node, "SETUSER");

        public override void Visit(ExecuteAsStatement node) => RefuseSetting(node, "EXECUTE AS");

        public override void Visit(RevertStatement node) => RefuseSetting(node, "REVERT");

        // CREATE, ALTER and CREATE OR ALTER TRIGGER, at table, database or server scope. Visit rather than
        // ExplicitVisit, so the body is still walked and a COMMIT in it is reported as well.
        public override void Visit(TriggerStatementBody node) =>
            Refuse(
                node,
                node switch
                {
                    CreateOrAlterTriggerStatement => "CREATE OR ALTER TRIGGER",
                    AlterTriggerStatement => "ALTER TRIGGER",
                    _ => "CREATE TRIGGER",
                },
                FiresInsideTransactions);

        // ENABLE TRIGGER; DISABLE TRIGGER only stops one firing, so it is allowed.
        public override void Visit(EnableDisableTriggerStatement node)
        {
            if (node.TriggerEnforcement == TriggerEnforcement.Enable)
            {
                Refuse(node, "ENABLE TRIGGER", FiresInsideTransactions);
            }
        }

        public override void Visit(AlterTableTriggerModificationStatement node)
        {
            if (node.TriggerEnforcement == TriggerEnforcement.Enable)
            {
                Refuse(node, "ALTER TABLE … ENABLE TRIGGER", FiresInsideTransactions);
            }
        }

        // A call through a synonym is refused as a call anyway; this names the mistake at the CREATE.
        public override void Visit(CreateSynonymStatement node)
        {
            string? target = node.ForName?.BaseIdentifier?.Value;
            if (target is not null && (RefusedProcedures.ContainsKey(target) || IsExecuteSql(target)))
            {
                Refuse(node, "CREATE SYNONYM for " + target, "a call through the synonym would escape the gate");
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
                default:
                    // An executable form a newer parser adds is refused until the gate learns what it runs.
                    Refuse(
                        node,
                        "EXEC of " + node.ExecutableEntity?.GetType().Name,
                        "the gate does not recognise this form, so it cannot check what it runs");
                    break;
            }
        }

        private void CheckProcedure(ExecuteSpecification node, ExecutableProcedureReference procedure)
        {
            SchemaObjectName name = procedure.ProcedureReference.ProcedureReference.Name;
            string baseName = name.BaseIdentifier.Value;
            if (RefusedProcedures.TryGetValue(baseName, out (string Name, string Reason) refused))
            {
                Refuse(node, "EXEC " + refused.Name, refused.Reason);
            }
            else if (IsSystemProcedure(name) && IsExecuteSql(baseName))
            {
                // The statement is the first parameter, by position or as @stmt.
                ExecuteParameter? statement = procedure.Parameters.FirstOrDefault(parameter =>
                    string.Equals(parameter.Variable?.Name, "@stmt", StringComparison.OrdinalIgnoreCase))
                    ?? procedure.Parameters.FirstOrDefault(parameter => parameter.Variable is null);
                CheckLiteral(node, statement?.ParameterValue as StringLiteral, "sp_executesql");
            }
            else if (!(IsSystemProcedure(name) && AllowedSystemProcedures.ContainsKey(baseName)))
            {
                string called = string.Join('.', name.Identifiers.Select(identifier => identifier.Value));
                Refuse(node, "EXEC of procedure " + called, RunsUncheckedCode);
            }
        }

        // An unqualified sp_ name resolves to the system procedure first, and a sys-qualified one is the system
        // procedure. Another schema names a different procedure; a database part (master..sp_executesql resolves through
        // that database's schemas) or a linked server is refused as a call too, since no script needs one.
        private static bool IsSystemProcedure(SchemaObjectName name) =>
            name.ServerIdentifier is null
            && name.DatabaseIdentifier is null
            && (name.SchemaIdentifier is null
                || string.Equals(name.SchemaIdentifier.Value, "sys", StringComparison.OrdinalIgnoreCase));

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

        private static bool IsExecuteSql(string name) => string.Equals(name, "sp_executesql", StringComparison.OrdinalIgnoreCase);

        // The text, upper-cased, of the first token from index in the direction of step that is not whitespace or a
        // comment, so a label names the keyword however the script spaces or comments it.
        private static string SignificantToken(IList<TSqlParserToken> tokens, int index, int step)
        {
            while (tokens[index].TokenType
                is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment)
            {
                index += step;
            }

            return tokens[index].Text.ToUpperInvariant();
        }

        private void RefuseSetting(TSqlFragment node, string setting)
        {
            if (!AllowedSessionSettings.ContainsKey(setting))
            {
                Refuse(node, setting, SessionSettingReasons.GetValueOrDefault(setting, SessionOutlivesScript));
            }
        }

        private void Refuse(TSqlFragment node, string statement, string reason) =>
            Violations.Add(string.Create(CultureInfo.InvariantCulture, $"line {node.StartLine}: {statement}: {reason}."));
    }
}
