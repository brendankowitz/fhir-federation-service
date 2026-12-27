using Microsoft.SqlServer.TransactSql.ScriptDom;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The build gate for the shipped migration scripts: every script parses, and none controls the runner's transaction,
/// session or applock outside a procedure body. The runner can detect such a script after it runs but cannot undo work
/// it committed, so the gate keeps one from shipping.
/// </summary>
public sealed class TransactionControlGateTests
{
    /// <summary>Gets every script the shipped assembly embeds, read by the same loader the runner uses.</summary>
    public static TheoryData<string> ShippedScripts =>
        [.. MigrationCatalog.Default.Sets.SelectMany(set => set.Scripts).Select(script => script.Id)];

    [Theory]
    [MemberData(nameof(ShippedScripts))]
    public void ShippedScript_ParsesAndPassesTheGate(string id)
    {
        MigrationScript script = MigrationCatalog.Default.Sets.SelectMany(set => set.Scripts).Single(script => script.Id == id);

        TransactionControlGate.Check(script.Text).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("CREATE TABLE x (a int); COMMIT;", "COMMIT")]
    [InlineData("/* c */ COMMIT", "COMMIT")]
    [InlineData("-- c\nCOMMIT", "COMMIT")]
    [InlineData("/* c */ ROLLBACK", "ROLLBACK")]
    [InlineData("CoMmIt TrAn", "COMMIT")]
    [InlineData("COMMIT WORK;", "COMMIT")]
    [InlineData("ROLLBACK WORK;", "ROLLBACK")]
    [InlineData("ROLLBACK TRANSACTION s;", "ROLLBACK")]
    [InlineData("BEGIN TRAN;", "BEGIN TRANSACTION")]
    [InlineData("BEGIN TRANSACTION t WITH MARK N'm';", "BEGIN TRANSACTION")]
    [InlineData("BEGIN DISTRIBUTED TRAN;", "BEGIN DISTRIBUTED TRANSACTION")]
    [InlineData("SAVE TRAN s;", "SAVE TRANSACTION")]
    [InlineData("SAVE TRANSACTION s;", "SAVE TRANSACTION")]
    [InlineData("USE master;", "USE")]
    [InlineData("SET XACT_ABORT OFF;", "SET XACT_ABORT")]
    [InlineData("SET XACT_ABORT ON;", "SET XACT_ABORT")]
    [InlineData("SET ANSI_NULLS, XACT_ABORT ON;", "SET XACT_ABORT")]
    [InlineData("SET IMPLICIT_TRANSACTIONS ON;", "SET IMPLICIT_TRANSACTIONS")]
    [InlineData("EXEC sp_releaseapplock @Resource = N'r', @LockOwner = N'Session';", "sp_releaseapplock")]
    [InlineData("EXEC sys.sp_releaseapplock @Resource = N'r';", "sp_releaseapplock")]
    [InlineData("EXECUTE [SP_RELEASEAPPLOCK] @Resource = N'r';", "sp_releaseapplock")]
    [InlineData("EXEC [master].[sys].[sp_releaseapplock] @Resource = N'r';", "sp_releaseapplock")]
    [InlineData("EXEC('COMMIT')", "COMMIT")]
    [InlineData("EXEC sp_executesql N'ROLLBACK'", "ROLLBACK")]
    [InlineData("EXEC sys.sp_executesql @stmt = N'COMMIT';", "COMMIT")]
    [InlineData("EXEC('EXEC(''COMMIT'')')", "COMMIT")]
    [InlineData("EXEC(N'EXEC sys.sp_releaseapplock @Resource = N''r'';')", "sp_releaseapplock")]
    [InlineData("INSERT INTO t EXEC('COMMIT');", "COMMIT")]
    [InlineData("DECLARE @s nvarchar(max) = N'SELECT 1'; EXEC (@s);", "not a single string literal")]
    [InlineData("EXEC (N'SELECT ' + N'1');", "not a single string literal")]
    [InlineData("DECLARE @s nvarchar(max) = N'SELECT 1'; EXEC sp_executesql @s;", "not a single string literal")]
    [InlineData("DECLARE @s nvarchar(max) = N'SELECT 1'; EXEC sp_executesql @stmt = @s;", "not a single string literal")]
    [InlineData("DECLARE @p sysname = N'sp_releaseapplock'; EXEC @p;", "variable")]
    [InlineData("IF 1 = 1 COMMIT;", "COMMIT")]
    [InlineData("IF 1 = 0 SELECT 1; ELSE ROLLBACK;", "ROLLBACK")]
    [InlineData("BEGIN CREATE TABLE x (a int); COMMIT; END", "COMMIT")]
    [InlineData("WHILE 1 = 0 BEGIN TRAN;", "BEGIN TRANSACTION")]
    [InlineData("BEGIN TRY CREATE TABLE x (a int); END TRY BEGIN CATCH ROLLBACK; END CATCH", "ROLLBACK")]
    [InlineData("BEGIN TRY SAVE TRAN s; END TRY BEGIN CATCH SELECT 1; END CATCH", "SAVE TRANSACTION")]
    [InlineData("CREATE TRIGGER [demo].[T] ON [demo].[X] AFTER INSERT AS ROLLBACK;", "ROLLBACK")]
    [InlineData("EXEC(N'CREATE TRIGGER [demo].[T] ON [demo].[X] AFTER INSERT AS COMMIT;')", "COMMIT")]
    [InlineData("CREATE TABLE x (a int;", "parse error")]
    [InlineData("EXEC('SELECT FROM WHERE');", "parse error")]
    [InlineData("sp_releaseapplock @Resource = N'r';", "sp_releaseapplock")]
    [InlineData("EXEC sp_sqlexec N'COMMIT';", "sp_sqlexec")]
    [InlineData("DECLARE @h int; EXEC [sys].[sp_prepare] @h OUTPUT, NULL, N'COMMIT';", "sp_prepare")]
    [InlineData("DECLARE @h int; EXEC SP_PREPEXEC @h OUTPUT, NULL, N'COMMIT';", "sp_prepexec")]
    [InlineData("EXEC [master].[sys].[sp_execute] 1;", "sp_execute")]
    [InlineData("DECLARE @c int; EXEC sys.sp_cursoropen @c OUTPUT, N'SELECT 1';", "sp_cursoropen")]
    [InlineData("DECLARE @h int; EXEC \"sp_cursorprepare\" @h OUTPUT, NULL, N'SELECT 1', 1;", "sp_cursorprepare")]
    [InlineData("DECLARE @h int, @c int; EXEC sp_cursorprepexec @h OUTPUT, @c OUTPUT, NULL, N'SELECT 1';", "sp_cursorprepexec")]
    [InlineData("DECLARE @c int; EXECUTE [Sp_CursorExecute] 1, @c OUTPUT;", "sp_cursorexecute")]
    [InlineData("EXEC(N'EXEC sp_sqlexec N''SELECT 1'';')", "sp_sqlexec")]
    [InlineData("SET ANSI_DEFAULTS ON;", "SET ANSI_DEFAULTS")]
    [InlineData("SET ANSI_DEFAULTS OFF;", "SET ANSI_DEFAULTS")]
    [InlineData("SET LOCK_TIMEOUT 1000;", "SET LOCK_TIMEOUT")]
    [InlineData("IF 1 = 1 SET LOCK_TIMEOUT -1;", "SET LOCK_TIMEOUT")]
    [InlineData("EXEC(N'SET LOCK_TIMEOUT 0;')", "SET LOCK_TIMEOUT")]
    [InlineData("SET ROWCOUNT 1; CREATE TABLE [demo].[X] ([Note] nvarchar(10) NULL);", "SET ROWCOUNT")]
    [InlineData("IF 1 = 1 SET ROWCOUNT 1;", "SET ROWCOUNT")]
    [InlineData("SET NOCOUNT ON;", "SET NOCOUNT")]
    [InlineData("SET NOCOUNT ON; SET ANSI_NULLS ON;", "SET ANSI_NULLS")]
    [InlineData("SET DATEFORMAT dmy;", "SET DATEFORMAT")]
    [InlineData("SET DEADLOCK_PRIORITY /* low */ LOW, CONTEXT_INFO 0x01;", "SET CONTEXT_INFO")]
    [InlineData("SET STATISTICS IO ON;", ": SET STATISTICS: ")]
    [InlineData("SET /* plan */ STATISTICS XML OFF;", ": SET STATISTICS: ")]
    [InlineData("SET OFFSETS SELECT ON;", ": SET OFFSETS: ")]
    [InlineData("SET IDENTITY_INSERT [demo].[X] ON;", ": SET IDENTITY_INSERT: ")]
    [InlineData("SET TEXTSIZE 10;", ": SET TEXTSIZE: ")]
    [InlineData("SET ERRLVL 1;", ": SET ERRLVL: ")]
    [InlineData("SET DEADLOCK_PRIORITY LOW; SET LANGUAGE us_english;", "SET LANGUAGE")]
    [InlineData("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;", "SET TRANSACTION ISOLATION LEVEL")]
    [InlineData("SETUSER;", "SETUSER")]
    [InlineData("EXEC(N'SET ROWCOUNT 1;')", "SET ROWCOUNT")]
    [InlineData("EXEC sp_executesql N'SET NOCOUNT ON;'", "SET NOCOUNT")]
    [InlineData("EXECUTE AS USER = N'reader';", "EXECUTE AS")]
    [InlineData("EXECUTE AS CALLER;", "EXECUTE AS")]
    [InlineData("REVERT;", "REVERT")]
    [InlineData("EXEC(N'EXECUTE AS USER = N''reader''; SELECT 1; REVERT;')", "EXECUTE AS")]
    [InlineData("CREATE SYNONYM [demo].[Run] FOR sp_executesql;", "CREATE SYNONYM")]
    [InlineData("CREATE SYNONYM [demo].[Run] FOR [master].[sys].[SP_RELEASEAPPLOCK];", "CREATE SYNONYM")]
    [InlineData("CREATE SYNONYM [demo].[Run] FOR \"sys\".\"sp_prepexec\";", "CREATE SYNONYM")]
    [InlineData("EXEC(N'CREATE SYNONYM [demo].[Run] FOR sys.sp_cursoropen;')", "CREATE SYNONYM")]
    [InlineData("EXEC [demo].[Answer];", "EXEC of procedure demo.Answer")]
    [InlineData("EXECUTE demo.p @a = 1;", "EXEC of procedure demo.p")]
    [InlineData("exec \"demo\".\"P\";", "EXEC of procedure demo.P")]
    [InlineData("EXEC [db].[demo].[P];", "EXEC of procedure db.demo.P")]
    [InlineData("demo.P;", "EXEC of procedure demo.P")]
    [InlineData("DECLARE @r int; EXEC @r = [demo].[P];", "EXEC of procedure demo.P")]
    [InlineData("DECLARE @p sysname = N'demo.P'; EXECUTE @p;", "variable")]
    [InlineData("INSERT INTO t EXEC [demo].[P];", "EXEC of procedure demo.P")]
    [InlineData("IF 1 = 1 EXEC demo.P;", "EXEC of procedure demo.P")]
    [InlineData("WHILE 1 = 0 EXEC demo.P;", "EXEC of procedure demo.P")]
    [InlineData("BEGIN EXEC demo.P; END", "EXEC of procedure demo.P")]
    [InlineData("BEGIN TRY EXEC demo.P; END TRY BEGIN CATCH SELECT 1; END CATCH", "EXEC of procedure demo.P")]
    [InlineData("BEGIN TRY SELECT 1; END TRY BEGIN CATCH EXEC demo.P; END CATCH", "EXEC of procedure demo.P")]
    [InlineData("EXEC(N'EXEC [demo].[P];')", "EXEC of procedure demo.P")]
    [InlineData("EXEC sp_executesql N'demo.P;'", "EXEC of procedure demo.P")]
    [InlineData("EXEC sp_getapplock @Resource = N'r', @LockMode = N'Shared';", "EXEC of procedure sp_getapplock")]
    [InlineData("EXEC sp_executesql_helper;", "EXEC of procedure sp_executesql_helper")]
    [InlineData("EXEC [demo].[sp_executesql] N'SELECT 1';", "EXEC of procedure demo.sp_executesql")]
    [InlineData("EXEC [linked].[master].[sys].[sp_executesql] N'SELECT 1';", "EXEC of procedure linked.master.sys.sp_executesql")]
    [InlineData("EXEC [master].[sys].[sp_executesql] N'SELECT 1;'", "EXEC of procedure master.sys.sp_executesql")]
    [InlineData("master..sp_executesql N'SELECT 1'", "EXEC of procedure master..sp_executesql")]
    [InlineData("DECLARE @p sysname = N'demo.P'; INSERT INTO t EXEC @p;", "variable")]
    [InlineData("EXEC(N'EXEC demo.P') AT [srv];", "EXEC of procedure demo.P")]
    [InlineData("CREATE TRIGGER [demo].[T] ON [demo].[X] AFTER INSERT AS SELECT 1;", "CREATE TRIGGER")]
    [InlineData("CREATE TRIGGER [T] ON DATABASE FOR CREATE_TABLE AS SELECT 1;", "CREATE TRIGGER")]
    [InlineData("CREATE TRIGGER [T] ON ALL SERVER FOR LOGON AS SELECT 1;", "CREATE TRIGGER")]
    [InlineData("ALTER TRIGGER [demo].[T] ON [demo].[X] AFTER INSERT AS SELECT 1;", "ALTER TRIGGER")]
    [InlineData("ALTER TRIGGER [T] ON DATABASE FOR DROP_TABLE AS SELECT 1;", "ALTER TRIGGER")]
    [InlineData("CREATE OR ALTER TRIGGER [demo].[T] ON [demo].[X] INSTEAD OF DELETE AS SELECT 1;", "CREATE OR ALTER TRIGGER")]
    [InlineData("ENABLE TRIGGER [demo].[T] ON [demo].[X];", "ENABLE TRIGGER")]
    [InlineData("ENABLE TRIGGER ALL ON DATABASE;", "ENABLE TRIGGER")]
    [InlineData("ALTER TABLE [demo].[X] ENABLE TRIGGER [T];", "ENABLE TRIGGER")]
    [InlineData("EXEC(N'CREATE TRIGGER [demo].[T] ON [demo].[X] AFTER INSERT AS SELECT 1;')", "CREATE TRIGGER")]
    public void Check_RefusesTransactionSessionApplockOrCallControlOutsideAProcedureBody(string sql, string expected)
    {
        IReadOnlyList<string> violations = TransactionControlGate.Check(sql);

        violations.ShouldNotBeEmpty();
        violations.ShouldContain(violation => violation.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("CREATE TABLE [demo].[X] ([Id] int NOT NULL);")]
    [InlineData("ALTER TABLE [demo].[X] ADD [Note] varchar(10) COLLATE Latin1_General_100_BIN2_UTF8 NULL;")]
    [InlineData("SELECT 'COMMIT';")]
    [InlineData("SELECT N'ROLLBACK TRAN; USE master;';")]
    [InlineData("-- COMMIT\nSELECT 1;")]
    [InlineData("/* ROLLBACK\nBEGIN TRAN */ SELECT 1;")]
    [InlineData("DECLARE @v int; SET @v = 1;")]
    [InlineData("DECLARE @c CURSOR; SET @c = CURSOR FOR SELECT 1;")]
    [InlineData("EXEC(N'DECLARE @v int; SET @v = 1;')")]
    [InlineData("EXEC(N'CREATE SCHEMA [demo] AUTHORIZATION [dbo];')")]
    [InlineData("EXEC(N'SELECT ''COMMIT'';')")]
    [InlineData("EXEC sp_executesql N'SELECT 1;'")]
    [InlineData("CREATE SYNONYM [demo].[XAlias] FOR [demo].[X];")]
    [InlineData(
        """
        CREATE PROCEDURE [demo].[Append] AS
        BEGIN
            SET XACT_ABORT ON;
            BEGIN TRAN;
            SAVE TRAN s;
            BEGIN TRY
                INSERT INTO [demo].[X] ([Id]) VALUES (1);
                COMMIT;
            END TRY
            BEGIN CATCH
                IF XACT_STATE() <> 0 ROLLBACK;
                THROW;
            END CATCH
        END
        """)]
    [InlineData("ALTER PROCEDURE [demo].[P] AS BEGIN TRANSACTION; COMMIT TRANSACTION;")]
    [InlineData("CREATE OR ALTER PROCEDURE [demo].[P] AS BEGIN BEGIN DISTRIBUTED TRAN; ROLLBACK; END")]
    [InlineData("CREATE PROCEDURE [demo].[P] AS EXEC sp_releaseapplock @Resource = N'r'; DECLARE @s nvarchar(max) = N''; EXEC (@s);")]
    [InlineData("EXEC(N'CREATE PROCEDURE [demo].[P] AS BEGIN SET XACT_ABORT ON; BEGIN TRAN; COMMIT; IF @@TRANCOUNT > 0 ROLLBACK; END')")]
    [InlineData("EXEC sp_executesql N'CREATE PROCEDURE [demo].[P] AS BEGIN TRAN; ROLLBACK;';")]
    [InlineData("EXEC sys.sp_executesql N'SELECT 1;'")]
    [InlineData("[SYS].[SP_EXECUTESQL] N'SELECT 1'")]
    [InlineData("CREATE PROCEDURE [demo].[P] AS BEGIN SET LOCK_TIMEOUT 1000; SELECT 1; END")]
    [InlineData("CREATE PROCEDURE [demo].[P] AS BEGIN SET ROWCOUNT 1; SET NOCOUNT ON; SELECT 1; END")]
    [InlineData("CREATE PROCEDURE [demo].[P] AS BEGIN EXECUTE AS CALLER; SELECT 1; REVERT; END")]
    [InlineData("CREATE PROCEDURE [demo].[Outer] AS EXEC [demo].[Inner];")]
    [InlineData("CREATE OR ALTER PROCEDURE [demo].[Outer] AS BEGIN IF 1 = 1 EXEC demo.Callee; INSERT INTO t EXEC demo.Callee; END")]
    [InlineData("EXEC(N'CREATE PROCEDURE [demo].[Outer] AS EXEC [demo].[Inner];')")]
    [InlineData("DISABLE TRIGGER [demo].[T] ON [demo].[X];")]
    public void Check_AllowsPlainScripts_LiteralExec_AndCallsOrTransactionControlInsideAProcedureBody(string sql)
    {
        TransactionControlGate.Check(sql).ShouldBeEmpty();
    }

    // Each ScriptDom statement type that sets session state or the security context, with a sample that parses to it and
    // the label the gate must refuse it under. Allow-list entries match that label, so it must name the option.
    private static readonly Dictionary<Type, (string Sql, string Label)> SessionStatementSamples = new()
    {
        [typeof(PredicateSetStatement)] = ("SET NOCOUNT ON;", "SET NOCOUNT"),
        [typeof(SetStatisticsStatement)] = ("SET STATISTICS IO ON;", "SET STATISTICS"),
        [typeof(SetOffsetsStatement)] = ("SET OFFSETS SELECT ON;", "SET OFFSETS"),
        [typeof(SetIdentityInsertStatement)] = ("SET IDENTITY_INSERT [demo].[X] ON;", "SET IDENTITY_INSERT"),
        [typeof(SetRowCountStatement)] = ("SET ROWCOUNT 1;", "SET ROWCOUNT"),
        [typeof(SetTextSizeStatement)] = ("SET TEXTSIZE 10;", "SET TEXTSIZE"),
        [typeof(SetTransactionIsolationLevelStatement)] =
            ("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;", "SET TRANSACTION ISOLATION LEVEL"),
        [typeof(SetCommandStatement)] = ("SET DATEFORMAT dmy;", "SET DATEFORMAT"),
        [typeof(SetErrorLevelStatement)] = ("SET ERRLVL 1;", "SET ERRLVL"),
        [typeof(SetUserStatement)] = ("SETUSER;", "SETUSER"),
        [typeof(ExecuteAsStatement)] = ("EXECUTE AS CALLER;", "EXECUTE AS"),
        [typeof(RevertStatement)] = ("REVERT;", "REVERT"),
    };

    // Statement types the enumeration below finds that are not session state, each with why and a sample the gate must
    // allow.
    private static readonly Dictionary<Type, string> AllowedSetStatementSamples = new()
    {
        // SET @variable assigns a local variable, which ends with the batch.
        [typeof(SetVariableStatement)] = "DECLARE @v int; SET @v = 1;",
    };

    // ScriptDom has no common base for SET statements, so this enumerates them by name and base type: every concrete
    // statement type whose name starts with Set, every SetOnOffStatement subtype (PredicateSetStatement is one), and
    // ExecuteAsStatement and RevertStatement. A type a parser upgrade adds under those names fails here until it has a
    // sample above that the gate refuses under its label, or it is listed as allowed. A session statement named
    // otherwise would not be found; ALTER DATABASE … SET and the other Alter…Set… types are persistent DDL, not session
    // settings, and are not enumerated.
    [Fact]
    public void EverySessionStatementTypeInScriptDom_IsRefusedUnderItsLabelOrExplicitlyAllowed()
    {
        Type[] found =
        [
            .. typeof(TSqlStatement).Assembly.GetTypes()
                .Where(type => typeof(TSqlStatement).IsAssignableFrom(type) && !type.IsAbstract)
                .Where(type =>
                    type.Name.StartsWith("Set", StringComparison.Ordinal)
                    || typeof(SetOnOffStatement).IsAssignableFrom(type)
                    || type == typeof(ExecuteAsStatement)
                    || type == typeof(RevertStatement))
                .OrderBy(type => type.Name, StringComparer.Ordinal),
        ];

        found.Select(type => type.Name).ShouldBe(
            SessionStatementSamples.Keys.Concat(AllowedSetStatementSamples.Keys).Select(type => type.Name).Order(StringComparer.Ordinal),
            "Every SET-style statement type needs a refused or allowed sample.");
        foreach (Type type in found)
        {
            if (AllowedSetStatementSamples.TryGetValue(type, out string? allowedSql))
            {
                LastStatement(allowedSql).ShouldBeOfType(type, allowedSql);
                TransactionControlGate.Check(allowedSql).ShouldBeEmpty(allowedSql);
                continue;
            }

            (string sql, string label) = SessionStatementSamples[type];
            LastStatement(sql).ShouldBeOfType(type, sql);
            TransactionControlGate.Check(sql).ShouldContain(
                violation => violation.Contains(": " + label + ": ", StringComparison.Ordinal),
                $"{sql} must be refused as {label}.");
        }
    }

    private static TSqlStatement LastStatement(string sql)
    {
        TSqlFragment fragment = new TSql180Parser(true).Parse(new StringReader(sql), out IList<ParseError> errors);
        errors.ShouldBeEmpty(sql);
        return ((TSqlScript)fragment).Batches.Single().Statements[^1];
    }

    [Fact]
    public void Check_RefusesACallToAProcedureThatAnEarlierScriptDefined()
    {
        // Each script is gated on its own, as the shipped-script theory does: the definition passes, but a later
        // script's call to it is refused, because the body would run inside that later script's transaction.
        const string defines = "CREATE PROCEDURE [demo].[Finish] AS COMMIT;";
        const string calls = "INSERT INTO [demo].[X] ([Id]) VALUES (1); EXEC [demo].[Finish];";

        TransactionControlGate.Check(defines).ShouldBeEmpty();
        TransactionControlGate.Check(calls).ShouldHaveSingleItem().ShouldContain("EXEC of procedure demo.Finish");
    }
}
