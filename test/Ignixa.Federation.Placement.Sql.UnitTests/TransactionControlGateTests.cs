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
    [InlineData("CREATE SYNONYM [demo].[Run] FOR sp_executesql;", "CREATE SYNONYM")]
    [InlineData("CREATE SYNONYM [demo].[Run] FOR [master].[sys].[SP_RELEASEAPPLOCK];", "CREATE SYNONYM")]
    [InlineData("CREATE SYNONYM [demo].[Run] FOR \"sys\".\"sp_prepexec\";", "CREATE SYNONYM")]
    [InlineData("EXEC(N'CREATE SYNONYM [demo].[Run] FOR sys.sp_cursoropen;')", "CREATE SYNONYM")]
    public void Check_RefusesTransactionSessionOrApplockControlOutsideAProcedureBody(string sql, string expected)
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
    [InlineData("SET NOCOUNT ON; SET ANSI_NULLS ON;")]
    [InlineData("EXEC(N'CREATE SCHEMA [demo] AUTHORIZATION [dbo];')")]
    [InlineData("EXEC(N'SELECT ''COMMIT'';')")]
    [InlineData("EXEC sp_executesql N'SELECT 1;'")]
    [InlineData("EXEC [demo].[Answer];")]
    [InlineData("EXEC sp_getapplock @Resource = N'r', @LockMode = N'Shared';")]
    [InlineData("CREATE SYNONYM [demo].[XAlias] FOR [demo].[X];")]
    [InlineData("EXEC sp_executesql_helper;")]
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
    public void Check_AllowsPlainScripts_LiteralExec_AndTransactionControlInsideAProcedureBody(string sql)
    {
        TransactionControlGate.Check(sql).ShouldBeEmpty();
    }
}
