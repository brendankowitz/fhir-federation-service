using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The build gate that keeps the migrations from opening the activation gate (vNext A3.4a): in every shipped script,
/// procedure bodies and <c>EXEC</c> literals included, a value assigned or inserted into a <c>GateState</c> column must be
/// the literal <c>'Closed'</c>, and anything the gate cannot resolve to that literal is refused. Only A3.4c's reopen may
/// write <c>'Open'</c>, through an exception that does not exist yet.
/// </summary>
public sealed class GateStateLiteralGateTests
{
    // The embedded scripts, read by the runner's loader without the schema manifest: the gate does not depend on the
    // manifest being fresh, so a migration pull request sees its gate result before the manifest is regenerated.
    private static readonly IReadOnlyList<MigrationScript> Shipped =
    [
        .. MigrationCatalog.Load(typeof(MigrationCatalog).Assembly, MigrationCatalog.ResourceRoot, MigrationCatalog.RegisteredSets)
            .SelectMany(set => set.Scripts),
    ];

    /// <summary>Gets the id of every embedded migration script.</summary>
    public static TheoryData<string> ShippedScripts => [.. Shipped.Select(script => script.Id)];

    [Theory]
    [MemberData(nameof(ShippedScripts))]
    public void ShippedScript_AssignsGateStateOnlyTheLiteralClosed(string id)
    {
        GateStateLiteralGate.Check(Shipped.Single(script => script.Id == id).Text).ShouldBeEmpty();
    }

    [Theory]
    // INSERT: VALUES, several rows, SELECT, EXEC, and no column list.
    [InlineData("INSERT INTO [unit].[Activation] ([ActivationId], [GateState]) VALUES (NEWID(), 'Open');", "INSERT")]
    [InlineData("INSERT INTO [unit].[Activation] ([GateState], [KeyId]) VALUES ('Closed', 'k'), ('Open', 'k');", "INSERT")]
    [InlineData("INSERT [unit].[Activation] ([GateState]) VALUES (N'Open');", "INSERT")]
    [InlineData("INSERT INTO [unit].[Activation] ([GateState]) VALUES ('closed');", "INSERT")]
    [InlineData("INSERT INTO [unit].[Activation] ([GateState]) VALUES (DEFAULT);", "INSERT")]
    [InlineData("INSERT INTO [unit].[Activation] ([Singleton], [GateState]) SELECT 1, 'Open';", "INSERT")]
    [InlineData("INSERT INTO [unit].[Activation] ([GateState]) SELECT [GateState] FROM [demo].[Source];", "INSERT")]
    [InlineData("INSERT INTO [unit].[Activation] ([GateState]) SELECT * FROM [demo].[Source];", "INSERT")]
    [InlineData("INSERT INTO [unit].[Activation] ([GateState]) SELECT 'Closed' UNION ALL SELECT 'Open';", "INSERT")]
    [InlineData("INSERT INTO [unit].[Activation] ([GateState]) EXEC [demo].[P];", "INSERT")]
    [InlineData("INSERT INTO [unit].[Activation] VALUES (1, NEWID(), N'd', 'Closed', 0, 'k');", "column list")]
    [InlineData("INSERT INTO [unit].[Activation] SELECT * FROM [demo].[Source];", "column list")]
    // UPDATE SET, through the table name, an alias, a variable or a parameter.
    [InlineData("UPDATE [unit].[Activation] SET [GateState] = 'Open';", "UPDATE")]
    [InlineData("UPDATE [unit].[Activation] SET [KeyId] = 'k', [GateState] = N'Open' WHERE [Singleton] = 1;", "UPDATE")]
    [InlineData("UPDATE [unit].[Activation] SET GATESTATE = 'Open';", "UPDATE")]
    [InlineData("UPDATE a SET a.[GateState] = 'Open' FROM [unit].[Activation] AS a;", "UPDATE")]
    [InlineData("UPDATE a SET [GateState] = 'Open' FROM [unit].[Activation] a WHERE a.[Singleton] = 1;", "UPDATE")]
    [InlineData("UPDATE [unit].[Activation] SET [GateState] = CASE WHEN 1 = 1 THEN 'Closed' ELSE 'Open' END;", "UPDATE")]
    [InlineData("UPDATE [unit].[Activation] SET [GateState] = CONVERT(varchar(16), 'Open');", "UPDATE")]
    [InlineData("UPDATE [unit].[Activation] SET [GateState] += 'x';", "UPDATE")]
    [InlineData("DECLARE @state varchar(16) = 'Closed'; UPDATE [unit].[Activation] SET [GateState] = @state;", "UPDATE")]
    [InlineData("DECLARE @v varchar(16); UPDATE [unit].[Activation] SET @v = [GateState] = 'Open';", "UPDATE")]
    [InlineData("CREATE PROCEDURE [unit].[P] @state varchar(16) AS UPDATE [unit].[Activation] SET [GateState] = @state;", "UPDATE")]
    [InlineData("WITH g AS (SELECT * FROM [unit].[Activation]) UPDATE g SET [GateState] = 'Open';", "UPDATE")]
    // MERGE: both the update and the insert action.
    [InlineData(
        "MERGE [unit].[Activation] AS t USING (SELECT 1 AS s) AS src ON t.[Singleton] = src.s WHEN MATCHED THEN UPDATE SET t.[GateState] = 'Open';",
        "UPDATE")]
    [InlineData(
        "MERGE [unit].[Activation] AS t USING (SELECT 1 AS s) AS src ON t.[Singleton] = src.s WHEN NOT MATCHED THEN INSERT ([Singleton], [GateState]) VALUES (1, 'Open');",
        "MERGE")]
    [InlineData(
        "MERGE [unit].[Activation] AS t USING (SELECT 1 AS s) AS src ON t.[Singleton] = src.s WHEN NOT MATCHED THEN INSERT VALUES (1, NEWID(), N'd', 'Closed', 0, 'k');",
        "column list")]
    // Column defaults, inline, named, table-level and added later, and a computed GateState.
    [InlineData("CREATE TABLE [demo].[X] ([GateState] varchar(16) NOT NULL DEFAULT 'Open');", "DEFAULT")]
    [InlineData("CREATE TABLE [demo].[X] ([GateState] varchar(16) NOT NULL CONSTRAINT [DF_X] DEFAULT (('Open')));", "DEFAULT")]
    [InlineData("CREATE TABLE [demo].[X] ([GateState] varchar(16) NOT NULL DEFAULT (CONVERT(varchar(16), 'Closed')));", "DEFAULT")]
    [InlineData("ALTER TABLE [unit].[Activation] ADD CONSTRAINT [DF_Activation_GateState] DEFAULT 'Open' FOR [GateState];", "DEFAULT")]
    [InlineData("ALTER TABLE [demo].[X] ADD [GateState] varchar(16) NOT NULL DEFAULT 'Open';", "DEFAULT")]
    [InlineData("DECLARE @t TABLE ([GateState] varchar(16) DEFAULT 'Open');", "DEFAULT")]
    [InlineData("CREATE TABLE [demo].[X] ([Id] int NOT NULL, [GateState] AS 'Open');", "computed")]
    // OUTPUT INTO a GateState column, or with no column list.
    [InlineData(
        "DECLARE @t TABLE ([GateState] varchar(16)); UPDATE [unit].[Activation] SET [KeyId] = 'k' OUTPUT [deleted].[GateState] INTO @t ([GateState]);",
        "OUTPUT")]
    [InlineData(
        "DECLARE @t TABLE ([GateState] varchar(16)); UPDATE [unit].[Activation] SET [KeyId] = 'k' OUTPUT [deleted].[GateState] INTO @t;",
        "column list")]
    // Procedure and trigger bodies, EXEC literals at any depth, and dynamic SQL the gate cannot read.
    [InlineData("CREATE PROCEDURE [unit].[Reopen] AS BEGIN UPDATE [unit].[Activation] SET [GateState] = 'Open'; END", "UPDATE")]
    [InlineData("CREATE OR ALTER PROCEDURE [unit].[P] AS UPDATE [unit].[Activation] SET [GateState] = 'Open';", "UPDATE")]
    [InlineData("ALTER PROCEDURE [unit].[P] AS UPDATE [unit].[Activation] SET [GateState] = 'Open';", "UPDATE")]
    [InlineData("EXEC(N'CREATE PROCEDURE [unit].[P] AS UPDATE [unit].[Activation] SET [GateState] = ''Open'';')", "UPDATE")]
    [InlineData("EXEC(N'EXEC(N''UPDATE [unit].[Activation] SET [GateState] = ''''Open'''';'')')", "UPDATE")]
    [InlineData("EXEC sp_executesql N'UPDATE [unit].[Activation] SET [GateState] = ''Open'';'", "UPDATE")]
    [InlineData("CREATE TRIGGER [unit].[T] ON [unit].[Attempt] AFTER INSERT AS UPDATE [unit].[Activation] SET [GateState] = 'Open';", "UPDATE")]
    [InlineData("CREATE PROCEDURE [unit].[P] @s nvarchar(max) AS EXEC (@s);", "dynamic SQL")]
    [InlineData("CREATE PROCEDURE [unit].[P] @s nvarchar(max) AS EXEC sp_executesql @s;", "dynamic SQL")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS EXEC (N'SELECT ' + N'1');", "dynamic SQL")]
    [InlineData("CREATE PROCEDURE [unit].[P] @s nvarchar(max) AS EXEC sp_sqlexec @s;", "EXEC of procedure sp_sqlexec")]
    [InlineData("CREATE TABLE x (a int;", "parse error")]
    [InlineData("EXEC(N'UPDATE SET WHERE');", "parse error")]
    // A wildcard in a projection feeding GateState: physical positions are not expanded column ordinals.
    [InlineData("INSERT INTO [unit].[Activation] ([GateState], [KeyId]) SELECT 'Closed', * FROM [demo].[S];", "wildcard")]
    [InlineData("INSERT INTO [unit].[Activation] ([KeyId], [GateState]) SELECT s.*, 'Closed' FROM [demo].[S] AS s;", "wildcard")]
    [InlineData(
        "DECLARE @t TABLE ([GateState] varchar(16), [KeyId] varchar(64)); UPDATE [unit].[Activation] SET [KeyId] = 'k' OUTPUT 'Closed', [inserted].* INTO @t ([GateState], [KeyId]);",
        "wildcard")]
    [InlineData(
        "DECLARE @t TABLE ([GateState] varchar(16), [Id] int); MERGE [demo].[S] AS t USING [demo].[R] AS r ON t.[Id] = r.[Id] WHEN MATCHED THEN UPDATE SET t.[Id] = r.[Id] OUTPUT 'Closed', [inserted].* INTO @t ([GateState], [Id]);",
        "wildcard")]
    [InlineData(
        "MERGE [unit].[Activation] AS t USING (SELECT * FROM [demo].[S]) AS src ON t.[Singleton] = src.[Singleton] WHEN NOT MATCHED THEN INSERT ([GateState]) VALUES (src.[GateState]);",
        "MERGE")]
    // A procedure the gate cannot resolve to a schema-qualified name in this database.
    [InlineData("DECLARE @p sysname = N'unit.P'; EXEC @p;", "procedure named by a variable")]
    [InlineData("CREATE PROCEDURE [unit].[P] @p sysname AS EXEC @p;", "procedure named by a variable")]
    [InlineData("DECLARE @p sysname = N'unit.P'; INSERT INTO [demo].[X] ([Id]) EXEC @p;", "procedure named by a variable")]
    [InlineData("EXEC P;", "EXEC of procedure P")]
    [InlineData("CREATE PROCEDURE [unit].[Outer] AS EXEC [Inner];", "EXEC of procedure Inner")]
    [InlineData("EXEC [db].[unit].[P];", "EXEC of procedure db.unit.P")]
    [InlineData("EXEC [srv].[db].[unit].[P];", "EXEC of procedure srv.db.unit.P")]
    // The allow-list: a procedure outside our sets, a method-call assignment, and a write to a rowset function.
    [InlineData("EXEC [demo].[P];", "EXEC of procedure demo.P")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS EXEC [dbo].[Helper];", "EXEC of procedure dbo.Helper")]
    [InlineData("UPDATE [unit].[Activation] SET [KeyId].WRITE('x', 0, 1);", "method call")]
    [InlineData("INSERT INTO OPENQUERY([srv], 'SELECT [Id] FROM [demo].[X]') ([Id]) VALUES (1);", "write to a")]
    // Prepared-execution and string runners, under any schema and inside procedure bodies.
    [InlineData("EXEC sp_execute 1;", "sp_execute")]
    [InlineData("EXEC [sys].[sp_execute] 1;", "sp_execute")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS EXEC sys.sp_execute 1;", "sp_execute")]
    [InlineData("EXEC [demo].[sp_execute] 1;", "sp_execute")]
    [InlineData("DECLARE @c int; EXEC sp_cursorexecute 1, @c OUTPUT;", "sp_cursorexecute")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS BEGIN DECLARE @c int; EXEC [sys].[sp_cursorexecute] 1, @c OUTPUT; END", "sp_cursorexecute")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS BEGIN DECLARE @h int; EXEC sp_prepexec @h OUTPUT, NULL, N'SELECT 1'; END", "sp_prepexec")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS BEGIN DECLARE @h int, @c int; EXEC sp_cursorprepexec @h OUTPUT, @c OUTPUT, NULL, N'SELECT 1'; END", "sp_cursorprepexec")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS BEGIN DECLARE @c int; EXEC sys.sp_cursoropen @c OUTPUT, N'SELECT 1'; END", "sp_cursoropen")]
    // SELECT INTO, BULK INSERT and OPENROWSET(BULK …): writes the gate cannot see the columns of.
    [InlineData("SELECT 'Open' AS [GateState] INTO [demo].[X];", "SELECT INTO")]
    [InlineData("SELECT * INTO [demo].[Copy] FROM [unit].[Activation];", "SELECT INTO")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS SELECT [Id] INTO #t FROM [demo].[S];", "SELECT INTO")]
    [InlineData("BULK INSERT [unit].[Activation] FROM 'activation.dat';", "BULK INSERT")]
    [InlineData("INSERT INTO [demo].[X] ([Id]) SELECT 1 FROM OPENROWSET(BULK 'x.dat', SINGLE_CLOB) AS b;", "OPENROWSET(BULK")]
    [InlineData("INSERT INTO [unit].[Activation] ([GateState]) SELECT 'Closed' FROM OPENROWSET(BULK 'x.dat', SINGLE_CLOB) AS b;", "OPENROWSET(BULK")]
    // sp_executesql is inspected only unqualified or sys-qualified in this database.
    [InlineData("EXEC [master].[sys].[sp_executesql] N'SELECT 1;'", "EXEC of procedure master.sys.sp_executesql")]
    [InlineData("EXEC [srv].[master].[sys].[sp_executesql] N'SELECT 1;'", "EXEC of procedure srv.master.sys.sp_executesql")]
    [InlineData("master..sp_executesql N'SELECT 1'", "EXEC of procedure master..sp_executesql")]
    // Every other sys or unqualified sp_ procedure.
    [InlineData("EXEC sys.sp_MSforeachtable N'SELECT 1';", "EXEC of procedure sys.sp_MSforeachtable")]
    [InlineData("EXEC sp_rename N'unit.Activation.GateState', N'G', N'COLUMN';", "EXEC of procedure sp_rename")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS EXEC sp_getapplock @Resource = N'r', @LockMode = N'Exclusive';", "EXEC of procedure sp_getapplock")]
    [InlineData("CREATE PROCEDURE [unit].[P] AS EXEC [sys].[sp_addextendedproperty] N'n', N'v';", "EXEC of procedure sys.sp_addextendedproperty")]
    public void Check_RefusesAnyGateStateValueItCannotResolveToTheLiteralClosed(string sql, string expected)
    {
        IReadOnlyList<string> violations = GateStateLiteralGate.Check(sql);

        violations.ShouldNotBeEmpty(sql);
        violations.ShouldContain(violation => violation.Contains(expected, StringComparison.Ordinal), sql);
    }

    [Theory]
    [InlineData("UPDATE [unit].[Activation] SET [GateState] = 'Closed' WHERE [GateState] <> 'Closed';")]
    [InlineData("UPDATE a SET a.[GateState] = ('Closed') FROM [unit].[Activation] AS a;")]
    [InlineData("UPDATE [unit].[Activation] SET [GateState] = N'Closed', [KeyId] = @k;")]
    [InlineData("INSERT INTO [unit].[Activation] ([Singleton], [GateState]) VALUES (1, 'Closed'), (2, ('Closed'));")]
    [InlineData("INSERT INTO [unit].[Activation] ([Singleton], [GateState]) SELECT 1, 'Closed';")]
    [InlineData("INSERT INTO [unit].[Attempt] ([AttemptId]) VALUES (NEWID());")]
    [InlineData("INSERT INTO [demo].[X] DEFAULT VALUES;")]
    [InlineData("INSERT INTO [unit].[Attempt] ([AttemptId]) EXEC [unit].[P];")]
    [InlineData(
        "MERGE [unit].[Activation] AS t USING (SELECT 1 AS s) AS src ON t.[Singleton] = src.s WHEN MATCHED THEN UPDATE SET t.[GateState] = 'Closed' WHEN NOT MATCHED THEN INSERT ([Singleton], [GateState]) VALUES (1, 'Closed');")]
    [InlineData("CREATE TABLE [demo].[X] ([GateState] varchar(16) NOT NULL CONSTRAINT [DF_X] DEFAULT ('Closed'));")]
    [InlineData("ALTER TABLE [unit].[Activation] ADD CONSTRAINT [DF_Activation_GateState] DEFAULT ('Closed') FOR [GateState];")]
    [InlineData("CREATE TABLE [demo].[X] ([State] varchar(16) NOT NULL DEFAULT 'Open', CONSTRAINT [CK_X] CHECK ([State] IN ('Closed', 'Open')));")]
    [InlineData("ALTER TABLE [unit].[Activation] WITH CHECK ADD CONSTRAINT [CK_Activation_Open] CHECK ([GateState] = 'Closed' OR [ApprovalId] IS NOT NULL);")]
    [InlineData("SELECT [GateState] FROM [unit].[Activation] WITH (XLOCK, HOLDLOCK, ROWLOCK) WHERE [GateState] = 'Open';")]
    [InlineData("DECLARE @state varchar(16) = 'Open'; SELECT @state = [GateState] FROM [unit].[Activation];")]
    [InlineData("DECLARE @t TABLE ([Id] uniqueidentifier); UPDATE [unit].[Activation] SET [GateState] = 'Closed' OUTPUT [inserted].[ActivationId] INTO @t ([Id]);")]
    [InlineData("EXEC(N'CREATE PROCEDURE [unit].[Close] AS UPDATE [unit].[Activation] SET [GateState] = ''Closed'';')")]
    [InlineData("EXEC sp_executesql N'UPDATE [unit].[Activation] SET [GateState] = ''Closed'';'")]
    [InlineData("EXEC [unit].[P];")]
    [InlineData("EXEC [Placement].[InsertAttempt] @attemptId = NULL;")]
    [InlineData("EXEC sys.sp_executesql N'SELECT 1;'")]
    [InlineData("EXEC [sys].[sp_executesql] @stmt = N'UPDATE [unit].[Activation] SET [GateState] = ''Closed'';'")]
    [InlineData("INSERT INTO [demo].[X] ([Id]) SELECT [Id] FROM [demo].[S];")]
    [InlineData("SELECT [Id] FROM [demo].[S] WHERE [Id] IN (SELECT [Id] FROM [demo].[R]);")]
    [InlineData("INSERT INTO [unit].[Activation] ([GateState], [KeyId]) SELECT 'Closed', s.[KeyId] FROM (SELECT * FROM [demo].[S]) AS s;")]
    [InlineData("INSERT INTO [demo].[X] ([Id], [Note]) SELECT * FROM [demo].[S];")]
    public void Check_AllowsTheLiteralClosed_ReadsAndOtherColumns(string sql)
    {
        GateStateLiteralGate.Check(sql).ShouldBeEmpty(sql);
    }
}
