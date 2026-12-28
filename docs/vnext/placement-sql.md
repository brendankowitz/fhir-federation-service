# Placement SQL schema

**Status:** P1a, A3.1, A3.2 and A3.3a merged; A3.3b in progress. The migration runner and its checks are implemented. The `unit` set holds the activation row and, from A3.3a, the commit bookkeeping tables `Attempt`, `Receipt`, `ChainHead`, `PendingMembership` and `Seal`; the `ledger` set holds the mutation ledger's `Intent` and `OperationIdentity` tables (A3.1) and, from A3.3b, the `EncryptionCounter`; `placement` holds, from A3.3b's `0002_catalog`, the catalog's `Assignment`, `Identity`, `CreatePair` and `CatalogCounter` tables, the counter with its one seed row. The unit of work that takes F on the activation row and K application locks is A3.2 (see [write placement](write-placement.md#a32-implementation-unit-of-work-locks-and-runner)). No host calls the runner or the ledger yet. `VerifyAsync` compares the schema shape with a clean-install manifest ([#97](https://github.com/brendankowitz/fhir-federation-service/issues/97)).

The placement store keeps its state in one Azure SQL database. Its schema is forward-only: scripts embedded in the binary are applied in a fixed order, each exactly once, and every mismatch the checks can see between the database and the binary is refused rather than repaired. There are no down scripts, no repair command and no automatic fix. The checks cover the applied history, the exact-comparison rule, READ_COMMITTED_SNAPSHOT and, on verification, the shape of every registered schema against a clean-install manifest; see [What verification proves](#what-verification-proves).

## Projects

| Project | What it is |
|---|---|
| `src/Ignixa.Federation.Placement.Sql` | The scripts (embedded resources), the set catalog, and `PlacementSchema.MigrateAsync` and `PlacementSchema.VerifyAsync`. It references `Ignixa.Federation.Core` and `Microsoft.Data.SqlClient` only. |
| `test/Ignixa.Federation.Placement.Sql.UnitTests` | Pure tests in the solution: script parsing, checksums, the batch rule, catalog loading and the history checks. No Docker. |
| `test/Ignixa.Federation.Tests.PlacementSql` | The runner against a real SQL Server through Testcontainers. It needs Docker, is not in `Ignixa.Federation.slnx`, and runs in `.github/workflows/placement-sql.yml`. |

## Sets and scripts

A script lives at `src/Ignixa.Federation.Placement.Sql/Migrations/{set}/{NNNN}_{name}.sql`: `NNNN` is four digits, contiguous from `0001` within the set, and `name` is lowercase letters and digits in words joined by single underscores. Each set owns the SQL schema of the same name. Sets run in this fixed order, and each has one owner:

| Set | Owner | Contents |
|---|---|---|
| `control` | Linden | `0001_control_schema` creates the schema `control`; `0002_schema_migration` creates the history table `[control].[SchemaMigration]`. |
| `unit` | Rowan | `0001_unit_schema` creates the schema `unit`; `0002_activation` creates `[unit].[Activation]`, the single activation row (activation ID, database name, gate state, published watermark, identity-key lineage ID); `0003_attempt_tables` creates the commit bookkeeping tables (A3.3a); `0004_activation_gate` (A3.4a) adds the gate's version, pins, seal key floor, recovery, approval and incarnation columns and `CK_Activation_Open` to the activation row, creates `[unit].[GateTransition]` (insert-only gate history) and `[unit].[Publication]` (the published watermark, created empty), and closes an `Open` activation (see [Upgrading to the activation gate](#upgrading-to-the-activation-gate-a34a)). |
| `ledger` | Rowan | `0001_ledger_schema` creates the schema `ledger`; `0002_intent` creates `[ledger].[Intent]` (one row per ledger key L: state, admission ID, pinned target, sealed replay facts and their key version, row version) and `[ledger].[OperationIdentity]` (the frozen operation identity keys, indexed by identity). |
| `placement` | Linden | `0001_placement_schema` creates the schema `placement`; `0002_catalog` creates the placement catalog (A3.3b): `[placement].[Assignment]` (one row per placement key: shard, placement epoch, version), `[placement].[Identity]` (one row per exact shard, type and id: the key it was placed by, its epoch, state and reservation owner), `[placement].[CreatePair]` (each reserved create's target, sentinel and provisional expected owner) and `[placement].[CatalogCounter]` (the single committed catalog version base, at 0); `0003_advance_catalog_counter` creates `[placement].[AdvanceCatalogCounter]` (A3.3c-1), the only way to advance the counter or change an attempt's catalog range; `0004_insert_attempt` creates `[placement].[InsertAttempt]` (A3.3c-2a), the runtime's only way to insert an attempt, which allocates its range in the same call. |

No foreign key crosses sets, and a set's objects reference only its own schema, so each owner numbers and evolves their set independently, with one exception. `[placement].[AdvanceCatalogCounter]` (A3.3c-1) reads `[unit].[Seal]` and updates `[unit].[Attempt]`, reaching both by ownership chaining. So a change to those unit objects' columns it uses (`[unit].[Attempt]`'s `AttemptId`, `CatalogCount` and `CatalogFirst`, and `[unit].[Seal]`'s `AttemptId`), or to either schema's owner, must be made together with the procedure, under the one schema owner both share (`dbo`). The runner does not check schema owners; `CatalogCounterTests.ThePlacementAndUnitSchemas_KeepOneOwner_SoTheProcedureChains` does.

**To add a script**, add the next-numbered file to the set's folder. Never edit, rename or renumber an applied script; add a new one instead. The file must be named exactly `{NNNN}_{name}.sql`, with a lowercase `.sql` extension.

**Every file under `Migrations` is embedded, and any nonconforming one is refused at load.** The project embeds `Migrations\**\*`, not just `*.sql`, and the loader refuses, naming the resource, any embedded resource under `Migrations/` that is not exactly `Migrations/{set}/{NNNN}_{name}.sql` with a registered `{set}`: a wrong extension (`.sql.bak`, `.SQL`, `.txt`), a wrong-case or malformed name (`0002_B.sql`), a file directly under `Migrations/` with no set folder, an unknown set folder, or a folder nested under a set (`ledger/sub/0001_x.sql`). A non-`.sql` file is never hashed or run. The reason: if the build skipped a misnamed file, a migration could vanish while the gap check passed (a misnamed last script leaves no gap) and `VerifyAsync` reported success without it. A unit test compares the shipped assembly's `Migrations/` resources with the files in the source tree, so a build change that stops embedding a file also fails.

**To add a set**, create its folder and add one line, its name, to `MigrationCatalog.RegisteredSets`, in the position it should run. Its first script creates its schema. The catalog is static: no reflection or assembly scanning discovers sets. Loading fails fast on a nonconforming file name or extension, a duplicate or missing number, a file with no set folder or nested below one, or a script under a folder that is not a registered set.

Each script commits in its own transaction with its history row. The exception is the `control` set's bootstrap: `0001_control_schema` and `0002_schema_migration` run before the history table exists, so they commit together, with both history rows, in one transaction. Use only DDL that is legal inside a user transaction.

The runner owns each script's transaction and database. A script never begins, commits, rolls back or saves a transaction, and never changes database. Three layers enforce this. The [build gate](#build-gate) parses every shipped script and fails the unit tests on any such statement outside a procedure body. The loader rejects any line that starts, after optional whitespace, with `BEGIN TRAN`, `BEGIN TRANSACTION`, `BEGIN DISTRIBUTED`, `COMMIT`, `ROLLBACK`, `SAVE TRAN`, `SAVE TRANSACTION` or `USE`, case-insensitive. At run time, the runner reads `CURRENT_TRANSACTION_ID()` when it begins each transaction, and after each script, in its transaction, reads `@@TRANCOUNT`, `XACT_STATE()`, `DB_NAME()` and `CURRENT_TRANSACTION_ID()`. It refuses with `ScriptChangedSession` unless they are 1, 1, the database it connected to and the same transaction id. That catches the same statements placed mid-line, and a pair that ends and restarts the transaction without changing the count, whether in the script or inside an `EXEC` or a called procedure (`EXEC(N'COMMIT; BEGIN TRAN')`). When the count is 0, or the id changed, the script ended the runner's transaction on the server before the check ran: work before its `COMMIT`, or after its `ROLLBACK`, may be committed without a history row, whatever the count, state or database it then left (`COMMIT; BEGIN TRAN; BEGIN TRAN;` leaves a count of 2). Without the id check, a count and state back to 1 would pass, and SqlClient would then fail the commit with an `InvalidOperationException`. Otherwise (a count above 0 with the id unchanged, a doomed transaction, or only the database changed) the script's transaction rolls back.

An `EXEC` or procedure call that changes the count (`EXEC(N'COMMIT')`, or a procedure that commits) never reaches that check. SQL Server raises error 266 when the call returns, keeps running the rest of the script even under `XACT_ABORT`, and SqlClient throws the error once the batch ends. The runner converts a `SqlException` carrying error 266 to `ScriptChangedSession`, with the `SqlException` as its inner exception: the rest of the script may have run with no transaction, so its work may be committed without a history row. The applock is released as on any other failure.

In every case where the *script* ended the runner's transaction, nothing is recorded for it, and the message says to inspect the set's schema and repair by hand before rerunning. Two cases still surface as a plain `SqlException`: a script that ends the runner's transaction and then fails in the same batch (`COMMIT;` followed by a failing statement), and a trigger that ends it (SQL Server error 3609, which aborts the batch); in both, work before the failure may be committed. A trigger on the history table that ends the transaction while the runner records the script is a different case: the history rows may be committed, as described under [Applock and timeout](#applock-and-timeout). These runtime refusals are detection after the fact, which is why the build gate and the loader keep such statements from shipping.

**Known limits of the line rule.** The build gate is the token-aware check for shipped scripts; the loader's line rule stays as a cheap check on whatever is embedded:

- it reads raw line starts, not tokens, so it refuses such a word at the start of a line inside a block comment or string, and lets one through after a leading comment or mid-line (the build gate and the runtime check catch those);
- it has no exemption for a `CREATE PROCEDURE`, `CREATE TRIGGER` or `CREATE FUNCTION` body, so a procedure body with a line that starts with `BEGIN TRAN` or `COMMIT` is refused at load even though the build gate allows it; the loader needs that exemption added before the first such procedure ships, as its message says.

### Build gate

`TransactionControlGate` in `test/Ignixa.Federation.Placement.Sql.UnitTests` parses every script in `MigrationCatalog.Default` (the same embedded scripts the runner loads) with `Microsoft.SqlServer.TransactSql.ScriptDom`, a test-only package, and `TransactionControlGateTests` fails the unit-test job in CI on any violation, one theory case per script id, naming the line and statement. A script that does not parse also fails. Outside a procedure body it refuses:

- `BEGIN TRAN`/`BEGIN TRANSACTION`, `BEGIN DISTRIBUTED TRANSACTION`, `COMMIT`, `ROLLBACK` and `SAVE TRAN`/`SAVE TRANSACTION`, in any form, wherever they appear: mid-line, after a comment, inside `IF`/`WHILE`/`BEGIN…END`/`TRY…CATCH`, and inside trigger and function bodies;
- `USE`;
- every session SET statement, `SETUSER`, `EXECUTE AS` and `REVERT`, with any value, at top level and inside an `EXEC` literal (a procedure body is exempt, as for everything in this list): a session setting or security context outlives the script and changes the runner's own statements after it. `SET XACT_ABORT`, `SET IMPLICIT_TRANSACTIONS`, `SET ANSI_DEFAULTS` (which sets implicit transactions with it) and `SET LOCK_TIMEOUT` would undo what the runner set (`XACT_ABORT ON` and `PlacementMigrationOptions.StatementLockTimeout`); `SET ROWCOUNT` would truncate the runner's metadata checks, such as the non-`BIN2` column check, so a column it should refuse would commit; `EXECUTE AS` would run those checks as another principal. The gate refuses the whole class rather than judging options one by one, labelling each statement by its keyword and each option of a multi-option `SET` separately. `SET @variable = …` is allowed, since it assigns a local variable. A short allow-list of labels in the gate, each with why it cannot affect the runner, is empty because no shipped script sets one. ScriptDom has no common base for SET statements, so a unit test enumerates its statement types by name and base type (every concrete type named `Set…`, every `SetOnOffStatement` subtype, and `ExecuteAsStatement` and `RevertStatement`) and fails when a parser upgrade adds one there that the gate neither refuses under its label nor allows; a session statement type named otherwise would not be found. The `ALTER DATABASE … SET` family is persistent DDL, not a session setting, and is outside this rule;
- every procedure call: `EXEC` or `EXECUTE` of a named procedure under any schema, quoting or case, a bare procedure name as the batch's first statement, `EXEC @variable`, `EXEC @r = …` and `INSERT … EXEC`, wherever it appears, including inside `IF`/`WHILE`/`BEGIN…END`/`TRY…CATCH` and inside an `EXEC` literal. The called procedure's body runs inside the runner's transaction and the gate never sees it, even when an earlier migration created it, so the gate refuses the call. `sp_releaseapplock` is named in the message, since it would release the runner's migration lock. The only exceptions are `sp_executesql` (next item) and a short allow-list of system procedures in the gate, each with why it cannot touch the transaction; the list is empty because no shipped script calls one. Both match only an unqualified or `sys`-qualified name with no database or server part, so `[demo].[sp_executesql]`, `master..sp_executesql` or a linked-server name is refused as a call;
- `EXEC` of anything but a single string literal (a concatenation or a variable), and `sp_executesql` with a statement that is not a single string literal. A literal is parsed and checked by the same rules, so `EXEC(N'COMMIT')` is refused and `EXEC(N'SELECT ''COMMIT''')` is allowed;
- `EXEC` of the other system procedures that run a string or a prepared statement, outright, under any schema, quoting or case: `sp_sqlexec`, `sp_prepare`, `sp_prepexec`, `sp_execute`, `sp_cursoropen`, `sp_cursorprepare`, `sp_cursorprepexec` and `sp_cursorexecute`;
- `CREATE SYNONYM` for any of those procedures, `sp_releaseapplock` or `sp_executesql`, under any schema or quoting. A call through any synonym is refused as a call anyway; this names the mistake where it is made;
- `CREATE TRIGGER`, `ALTER TRIGGER` and `CREATE OR ALTER TRIGGER` at any scope (a table or view, `ON DATABASE`, `ON ALL SERVER`), `ENABLE TRIGGER` and `ALTER TABLE … ENABLE TRIGGER`. A trigger runs inside the transaction of the statement that fires it, including a later migration's, so a shipped script cannot create or enable one directly. A procedure body is not analysed, so a procedure that would create a trigger when called, `CREATE PROCEDURE [demo].[P] AS EXEC(N'CREATE TRIGGER … AS COMMIT');`, passes; closing that is a follow-up. `DISABLE TRIGGER` is allowed.

The body of a `CREATE PROCEDURE`, `ALTER PROCEDURE` or `CREATE OR ALTER PROCEDURE` is exempt: a procedure runs later in its caller's transaction and may manage it, which the ledger's procedures need. Calls inside the body are allowed too, since defining a procedure runs nothing; the refusal falls on the script that calls it, so `EXEC(N'CREATE PROCEDURE [demo].[P] AS COMMIT;'); EXEC [demo].[P];` is refused at the call, and a later script's `EXEC [demo].[P];` is refused in that script. A trigger's body is still walked after the trigger is refused, so a `COMMIT` in it is reported as well; a function cannot contain transaction control at all. Every set's scripts, including the ledger set's, must pass this gate.

The gate checks only the migration scripts. A trigger or procedure that exists outside them (created by hand, or by another tool) is out of its scope; if one ends the runner's transaction during a migration, the runtime check is the second line: a procedure call that changes the count raises error 266, which the runner converts to `ScriptChangedSession`; a trigger that changes it raises error 3609 and aborts the batch, which surfaces as a plain `SqlException`; and either one that commits and begins again is caught by the transaction id. All of these are detection after the fact, with the work possibly committed.

**The GateState literal gate (A3.4a).** `GateStateLiteralGate`, beside it, keeps every migration script from opening the activation gate: any value a script assigns or inserts into a column named `GateState` must be the literal `'Closed'` (or `N'Closed'`, optionally in parentheses). `GateStateLiteralGateTests` runs it on every embedded script, read by the runner's loader without the schema manifest, so it reports before a migration pull request's manifest is regenerated. Unlike the transaction gate it walks every body, procedures, triggers and functions included, at top level and inside an `EXEC` or `sp_executesql` literal, and it matches the column by its last name part ignoring case, on any table, alias, table variable or common table expression. It checks `UPDATE … SET` and a `MERGE`'s `UPDATE SET` (including `SET @v = GateState = …` and compound assignment), `INSERT` and a `MERGE`'s `INSERT` (every `VALUES` row, or a single `SELECT` list), `OUTPUT … INTO`, column `DEFAULT`s (inline, named, or added `FOR [GateState]`) and a computed `GateState`. It refuses anything it cannot resolve to the literal: a variable or parameter, any expression, `DEFAULT`, `SELECT *`, a `UNION`, `INSERT … EXEC`, an `INSERT` or `OUTPUT … INTO` with no column list (except `DEFAULT VALUES`, whose defaults are checked), and dynamic SQL that is not a single literal, procedure bodies included. It does not follow a `GateState` renamed through a view, a common table expression's column list or a derived table's alias; `CK_Activation_Open` and the grants are the guards there. There is no exception for a reopen: A3.4c adds one, named, for its reopen procedure.

### History

`[control].[SchemaMigration]` has one row per applied script: `Set`, `Version`, `Name`, `Sha256`, `Sequence` and `AppliedAtUtc`. `Sequence` is an identity, so it records the order the rows were inserted; within a set, versions must have strictly increasing `Sequence` values, or the history is `BrokenHistory`. `AppliedAtUtc` is information only: server clocks can move back, so no check depends on it.

### Batch rule

Each script is one T-SQL batch and must not contain `GO`: the loader refuses any line whose first token is `GO`, whatever follows it (nothing, a count, `--`, `/* */`, `;` or anything else), case-insensitive. The token ends at the end of the line or at any character that cannot continue an identifier, so `GOTO label` and `GOVERNOR` load while `GO;`, `GO--x` and `go 5` are refused. A false refusal at load is harmless, whereas a missed separator fails partway through a migration, after earlier scripts may have committed. `CREATE SCHEMA`, `CREATE PROCEDURE`, `CREATE FUNCTION`, `CREATE VIEW` and `CREATE TRIGGER` must each be the first statement in a batch, so a script that creates one of them contains only that one statement. Anything else may be combined.

The runner sends the script text unchanged. It sends `SET XACT_ABORT ON; SET LOCK_TIMEOUT <StatementLockTimeout>;` as its own command before the script, and the session check and history insert as separate commands after it, all in the script's transaction.

### Checksum rule

The recorded checksum is SHA-256 over the script's UTF-8 bytes after a leading byte-order mark is removed and CRLF and lone CR line endings become LF. A checkout with CRLF line endings therefore hashes the same as one with LF, and `.gitattributes` keeps `Migrations/**/*.sql` at LF regardless. Any other change, even one character, changes the checksum, and both migration and verification refuse it as drift.

## Exact comparison

FHIR ids are case-sensitive; the default collation of a database usually is not. The rule for every set:

> Every character column in our schemas (`control`, and later `unit`, `ledger`, `placement`) declares an explicit `_BIN2` collation (`Latin1_General_100_BIN2`, or `Latin1_General_100_BIN2_UTF8` for varchar). Persisted keys and identity bytes use `varbinary`/`binary`.

Both entry points enforce it through `sys.columns`, `sys.objects`, `sys.table_types` and `sys.schemas`. A `char`, `varchar`, `nchar` or `nvarchar` column of a table, view, inline or multi-statement table-valued function, or user-defined table type in a registered schema, whose collation ends in neither `_BIN2` nor `_BIN2_UTF8`, fails with `NonBinaryCollation`. Migration checks the whole schema once after reading the history, even when nothing is pending, and again before each script commits, so a script that adds a folding column commits nothing. Verification checks the whole schema. Both therefore catch a column added outside the runner.

## Identities and grants

Two identities use the database. Neither needs a server-level permission.

Both connection strings must name the placement database with `Initial Catalog` (or `Database`). Two checks keep the runner out of a system database. First, `MigrateAsync` and `VerifyAsync` throw `ArgumentException`, before opening any connection, when the name is missing, empty or blank, because the session would otherwise use the login's default database, which may belong to another application, or when it is `master`, `model`, `msdb` or `tempdb`, compared case-insensitively after removing surrounding whitespace and one pair of enclosing brackets. That compares only the caller's spelling, and SQL Server resolves names by the instance collation, so an accent- or width-equivalent spelling can pass it. Second, straight after the connection opens, and before the applock, any check or any DDL, both methods run `SELECT DB_NAME()` and throw `PlacementSchemaException` with `SystemDatabase` when the server's answer is one of those four names, compared ordinally and ignoring case. Nothing has been read or changed by then.

The **migrator** runs `MigrateAsync` as a deployment step. This runner requires it to be a member of `db_owner`: it checks the membership first and refuses anyone else with `NotMigrator`, and its applock uses the `db_owner` principal (see [Applock and timeout](#applock-and-timeout)). That is the runner's rule, not SQL Server's; the DDL itself needs less.

```sql
ALTER ROLE [db_owner] ADD MEMBER [migrator];
```

The **runtime** identity runs `VerifyAsync`, the unit of work and the ledger, and never migrates; its complete grant script is under [Permission sets](#permission-sets). For `VerifyAsync` it needs `SELECT` on the history and `VIEW DEFINITION` on each registered schema (`control`, `unit`, `ledger` and `placement`), each granted on that schema and never database-wide. Without `VIEW DEFINITION`, `sys.columns` silently hides the tables, so the collation check would pass on columns it cannot see; verification refuses with `MetadataNotVisible` instead. The same grants let the shape check see the objects in those schemas: without them an object added to a schema would be invisible to it, so every registered set's first script creates its schema and the grant is required on every one, `placement` included. READ_COMMITTED_SNAPSHOT is read from the current database's row in `sys.databases`, which every user can see, so it needs no grant.

The verifying identity must also have no object-level `DENY` in a registered schema. The shape check detects accidental drift, not an administrator hiding objects from it: the visibility check asks only whether the identity holds `VIEW DEFINITION` on each schema (`HAS_PERMS_BY_NAME`), which does not prove that every object in it is visible, and the count backstop reads the same filtered catalog views. An extra object hidden from the identity by a `DENY` is therefore not detected. An expected object hidden by one is still refused, because the read does not find it, but it is reported as drift (an object or part expected and not found) rather than as a missing permission.

```sql
GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [runtime];
GRANT VIEW DEFINITION ON SCHEMA::[control] TO [runtime];
GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [runtime];
GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [runtime];
GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [runtime];
```

### Permission sets

The runtime identity's grants are exactly what its code uses; each slice that adds a statement adds its grant here. The script below is the complete set, `VerifyAsync`'s grants included. Two tests grant exactly their part of this script and hold the runtime to it: `LedgerTests.TheRuntimeIdentity_CanDoExactlyTheGrantedDml` grants every line but the `[placement]` table grants (it can verify, read every granted table, claim through a sealed unit and read the record back, and every other `INSERT`, `UPDATE`, `DELETE` or DDL on the `control`, `unit` and `ledger` tables is refused with permission denied), and `SqlPlacementCatalogTests.TheRuntimeIdentity_RunsTheCatalogUnderExactlyItsGrants` grants the unit of work's and the `[placement]` table grants (see A3.3b catalog runtime needs below).

| Object | Runtime grant | Used by |
|---|---|---|
| `[control].[SchemaMigration]` | `SELECT` | `VerifyAsync` |
| Schemas `[control]`, `[unit]`, `[ledger]` and `[placement]` | `VIEW DEFINITION`, on each schema and never database-wide | `VerifyAsync`: the exact-comparison rule and the shape check read the objects in these schemas; no object-level `DENY` may hide any of them (see [Identities and grants](#identities-and-grants)). It grants no access to data. |
| `[unit].[Activation]` | `SELECT` | The unit of work's shared fence F and its activation check (A3.2). Unchanged by A3.4a: the runtime never writes the gate, the pins, the floor, the recovery or the approval. |
| `[unit].[GateTransition]`, `[unit].[Publication]` | none | A3.4a: the gate's history and the published watermark. The runtime holds nothing on either; see the A3.4a gate tables below. |
| `[ledger].[Intent]` | `SELECT`, `INSERT` | The ledger's claim (insert `Claimed` if L has no row) and read by L. A3.3 onward adds `UPDATE` for transitions; nothing ever deletes. |
| `[ledger].[OperationIdentity]` | `SELECT`, `INSERT` | The frozen barrier, written with the claim and read with the record. Never updated or deleted. |
| `[unit].[Attempt]` | `SELECT` | A3.3a: one row per committed attempt (its existence means SQL committed); never deleted. Since A3.3c-2a the runtime inserts it only through `EXECUTE` on `[placement].[InsertAttempt]`, which fixes the range at insert (0 and `NULL`, or the range it allocates in the same call), and holds no `INSERT` on the table. |
| `[unit].[Receipt]` | `SELECT`, `INSERT` | A3.3a: one row per evidence record of an attempt. |
| `[unit].[ChainHead]` | `SELECT`, `INSERT`, `UPDATE ([Sequence], [ContentHash], [AttemptId])` | A3.3a: genesis is inserted; later records advance the head by compare-and-set on those three columns only. |
| `[unit].[PendingMembership]` | `SELECT`, `INSERT` | A3.3a: one row per key of the attempt's frozen lock set; read to find a key's latest, possibly unsettled, attempt. |
| `[ledger].[EncryptionCounter]` | `SELECT`, `UPDATE ([Reserved])` | A3.3b: the replay-fact encryption counter, one row per key version; a block is reserved by one `UPDATE … OUTPUT`. No `INSERT` or `DELETE`: the operator provisions each row. The column grant could set any value; only the code's one statement uses it (see below). |
| `[unit].[Seal]` | `SELECT`, `INSERT` | A3.3a: the settled marker, with the manifest hash it seals under a composite foreign key to `[unit].[Attempt]`; a missing row on a key's latest attempt means unsettled. Only settlement checks the seal hash. |
| `[placement].[Assignment]` | `SELECT`, `INSERT` | A3.3b: the catalog's claim inserts a placement key's assignment; reads resolve keys through it. Never updated or deleted. |
| `[placement].[Identity]` | `SELECT`, `INSERT`, `UPDATE ([State])` | A3.3b: a reserve inserts the target and sentinel rows; a transition changes only `State`, by a full-row compare. Never deleted. |
| `[placement].[CreatePair]` | `SELECT`, `INSERT` | A3.3b: one row per reserved create, inserted with its two identity rows; a later reserve reads it. Never updated or deleted. |
| `[placement].[CatalogCounter]` | `SELECT` | A3.3b: the committed catalog version base. runtime: SELECT only; it advances the counter only through `EXECUTE` on `[placement].[InsertAttempt]`, which reaches `[placement].[AdvanceCatalogCounter]` by ownership chaining (A3.3c-2a). |
| `[placement].[AdvanceCatalogCounter]` | none | A3.3c-1: advances the counter and sets an attempt's one-shot catalog range. Since A3.3c-2a the runtime holds no `EXECUTE` on it: it is reached only from `[placement].[InsertAttempt]`, by ownership chaining, so no committed attempt can be given a range. |
| `[placement].[InsertAttempt]` | `EXECUTE` | A3.3c-2a: the runtime's only way to insert an attempt, inside a unit's transaction, with its range fixed at insert. It reaches `[unit].[Attempt]`, `[placement].[AdvanceCatalogCounter]` and `[placement].[CatalogCounter]` by ownership chaining. |

```sql
GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [runtime];
GRANT VIEW DEFINITION ON SCHEMA::[control] TO [runtime];
GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [runtime];
GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [runtime];
GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [runtime];
GRANT SELECT ON OBJECT::[unit].[Activation] TO [runtime];
GRANT SELECT, INSERT ON OBJECT::[ledger].[Intent] TO [runtime];
GRANT SELECT, INSERT ON OBJECT::[ledger].[OperationIdentity] TO [runtime];
GRANT SELECT ON OBJECT::[unit].[Attempt] TO [runtime];
GRANT SELECT, INSERT ON OBJECT::[unit].[Receipt] TO [runtime];
GRANT SELECT, INSERT ON OBJECT::[unit].[ChainHead] TO [runtime];
GRANT UPDATE ([Sequence], [ContentHash], [AttemptId]) ON OBJECT::[unit].[ChainHead] TO [runtime];
GRANT SELECT, INSERT ON OBJECT::[unit].[PendingMembership] TO [runtime];
GRANT SELECT, INSERT ON OBJECT::[unit].[Seal] TO [runtime];
GRANT SELECT ON OBJECT::[ledger].[EncryptionCounter] TO [runtime];
GRANT UPDATE ([Reserved]) ON OBJECT::[ledger].[EncryptionCounter] TO [runtime];
GRANT SELECT, INSERT ON OBJECT::[placement].[Assignment] TO [runtime];
GRANT SELECT, INSERT ON OBJECT::[placement].[Identity] TO [runtime];
GRANT UPDATE ([State]) ON OBJECT::[placement].[Identity] TO [runtime];
GRANT SELECT, INSERT ON OBJECT::[placement].[CreatePair] TO [runtime];
GRANT SELECT ON OBJECT::[placement].[CatalogCounter] TO [runtime];
GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [runtime];
```

**A3.4a gate tables: no runtime grant.** `unit/0004_activation_gate` adds no runtime grant and changes none: the runtime keeps `SELECT` on `[unit].[Activation]` and holds nothing on `[unit].[GateTransition]` or `[unit].[Publication]`. `LedgerTests.TheRuntimeIdentity_CanDoExactlyTheGrantedDml` refuses it a read of either and every `INSERT`, `UPDATE` and `DELETE` on them, and an `UPDATE` of the gate's columns. The only DML on the gate tables in A3.4a-1 is the script's own close, run by the migrator (`db_owner`). Only procedures will write them; no non-migrator identity gets `INSERT`, `UPDATE` or `DELETE` on a gate table. The grants that come with those procedures are forthcoming, each with its pull request, and are not in the script above:

| Identity | Forthcoming grant | Arrives with |
|---|---|---|
| recovery (a separate principal) | `SELECT` on `[unit].[Activation]`, `[unit].[GateTransition]` (the `TransitionId` lookup) and `[unit].[Publication]` (the required watermark); `EXECUTE` on the bootstrap, close, re-key, re-pin and seal key floor procedures and on `[placement].[RaiseCatalogCounter]` | A3.4a-2 to A3.4a-4 |
| publisher (a separate principal) | `EXECUTE` on `[unit].[AdvancePublication]`, which takes shared F itself and reaches the tables by ownership chaining | A3.4a-5 |
| runtime | none on any of these procedures or gate tables beyond today's `SELECT` on `[unit].[Activation]` | — |

The runtime, recovery and publisher identities must be distinct principals. A write activation must refuse a runtime that holds `EXECUTE` on any A3.4a procedure or any write on `[unit].[GateTransition]` or `[unit].[Publication]` ([#167](https://github.com/brendankowitz/fhir-federation-service/issues/167)); A3.4c's reopen runs that check. The new tables are in `[unit]`, so the supported boundary below (no DML trigger on any `[unit]` or `[placement]` table) covers them.

**Provider requirement: never `DELAYED_DURABILITY = FORCED` (#141).** Forced delayed durability acknowledges commits before their log is on disk, so a crash can lose encryption counts already used and unit commits already acted on. `VerifyAsync` and the migrator refuse it (`DelayedDurabilityForced`). Because the setting can change while the server runs, the unit's fence check F and the counter's reservation also refuse it (503), each reading `sys.databases.delayed_durability` for `DB_ID()` in a statement it already sends, on the same connection: F adds a scalar subquery column to its activation read, and the reservation's `UPDATE` adds an `EXISTS` predicate while its closing read joins the same row. Per unit that is no extra statement or round trip, only one catalog row lookup; per reservation, two. `DISABLED` (the default) and `ALLOWED` are accepted: `ALLOWED` only lets a transaction opt in, and no placement statement or commit does. If the setting was ever FORCED while the ledger was in use, treat it as a possible loss of counter commits and retire every key version that could have sealed anything meanwhile (the rule below, and [write placement](write-placement.md#watermarks-and-lossy-restore)). If a crash or failover also occurred while it was FORCED, and that loss cannot be ruled out, unit and ledger commits may be lost too: the gate stays closed until suspected-placement-loss recovery (A3.4c) has run and the keys are retired, so until A3.4c exists, writes stay off.

**A3.3b operator step: provision each replay key version's counter.** Before a replay key version becomes current, an operator (the migrator identity, not the runtime) inserts its counter row at zero. Provision a row at zero only for a version with fresh key material: never reuse key material across key versions, databases or deployments. The 2^28 bound belongs to the AES key, and the counter counts per key version in one database, so key material reused under a second version, or in a second database or deployment, would give one AES key a second 2^28 allowance.

```sql
INSERT INTO [ledger].[EncryptionCounter] ([KeyVersion], [Reserved]) VALUES (@keyVersion, 0);
```

**What keeps the counter from decreasing.** The runtime's `UPDATE ([Reserved])` grant could set `Reserved` to any value in range, zero included; the database does not stop that. "Never decreases" is guaranteed by the code: `SqlEncryptionCounter` issues one fixed statement, `SET [Reserved] = [Reserved] + @count` with a positive `@count` and a `WHERE` clause that never passes 2^28, and nothing else in the runtime may use this grant. A stored procedure that only increments would not add protection here: the runtime identity also holds the replay keys, so a compromised runtime process is already outside what the counter can defend against.

Without the row, sealing under that version is refused (503) and `FederationLedgerEncryptionRefused` pages with `reason="missing"`. Never lower `Reserved` or reuse a key version. A database restore removes the rows provisioned after the backup and returns a version provisioned before the backup but first used after it to 0 or to its old count, so neither a missing row nor a restored 0 proves a version was never used. A failover that loses commits does the same from the new primary's last commit. After any actual or suspected loss of counter commits, a restored backup or a lossy failover alike, retire every key version that could have sealed anything between the last point the counter is known to be durable (the backup, or the new primary's last commit) and the recovery, whether or not its row survived, and make a new, freshly provisioned version current. Provision a missing row at 0 only for a version that has demonstrably never sealed anything; otherwise make a new version current (see [write placement](write-placement.md#watermarks-and-lossy-restore), #128). `EncryptionCounterTests.TheRuntimeIdentity_CanOnlyReadTheCounter_AndUpdateItsCount` holds the runtime to these two grants.

**A3.3b catalog runtime needs.** `SqlPlacementCatalog` writes the catalog only inside a unit of work, and its tables are insert-only for the runtime but for an identity row's `State`; nothing is ever deleted. `[placement].[CatalogCounter]`: runtime: SELECT only; it advances the counter only through `EXECUTE` on `[placement].[AdvanceCatalogCounter]` (A3.3c-1, below). Every catalog write is decided by the rows its `INSERT … OUTPUT` or `UPDATE … OUTPUT` returns, never by a row count, so `NOCOUNT` cannot mislead it. Each write sends `OUTPUT` into a table variable and selects it in the same batch, because `OUTPUT` without `INTO` fails on a table with an enabled trigger. The catalog requires exactly the keys it wrote: one assignment for a claim; for a reservation, both identity rows and then the pair row, two statements in one batch, three rows in all; and one identity row for a transition. Anything else, including a result a nonzero session `SET ROWCOUNT` truncates, fails the operation with a 503 and dooms the unit, so its commit is refused as `InvalidOperationException`; it is never a lost race. Each read's data statement starts with `SET ROWCOUNT 0`, so a nonzero session `SET ROWCOUNT` cannot truncate a read. Every read binds a parameter, so SqlClient runs it through `sp_executesql`, and a `SET` there reverts when that batch returns: the read leaves the session's setting as it found it. Every read checks pending membership on each key it decides on, including each input key it finds no row for, so a miss on a key whose latest attempt is unsealed asks for settlement too. That check is a second statement, after the data statement. In a unit both read latest-committed (`READCOMMITTEDLOCK`). A standalone read takes no lock hint: each statement reads its own READ_COMMITTED_SNAPSHOT snapshot, so it never waits behind another unit's uncommitted rows. That is still sound because an attempt's membership commits in the same transaction as its catalog rows, and its seal only later, so any catalog row the read sees comes with its attempt's membership. A name is read by a `PK_Identity` seek on the keyed id derived from it; there is no name index. That gives one row per name only because there is a single identity-key lineage, which is never replaced online (see [write placement](write-placement.md#identifiers-and-recovery)); a row stored under another key's bytes is invisible to a lookup by its true name, but a lookup that derives the stored id reads it and refuses it (503), because every row read is re-derived from its stored name and must match its stored id. A row a lookup or a snapshot read returns must also agree with its own key's assignment (the same registered shard and epoch), as in every locked read, or the read is a 503; a row naming a shard that is no longer registered is persisted-data inconsistency, never the router's `404`, because the host rejects an unknown route alias before any catalog access (see [write placement](write-placement.md)). A create read binds two parameters per registered shard to seek its destination, so past about 1,000 shards SQL Server's 2,100-parameter limit makes every create read a 503; that is far above the 16-shard soft limit and the 50-shard load target. A standalone read opens through the same open-and-fence code as a unit, so every check at F applies to it, the delayed-durability refusal included, and like every catalog read it returns no row whose key's latest attempt is unsealed: it asks for that attempt's settlement instead. `SqlPlacementCatalogTests.TheRuntimeIdentity_RunsTheCatalogUnderExactlyItsGrants` runs every catalog operation under exactly the unit of work's and the `[placement]` grants, and refuses an `UPDATE` of another column on each table, a `DELETE` from each, and an `UPDATE`, `INSERT` and `DELETE` on the counter.

**A3.3c-1 runtime needs: the catalog advance procedure.** `placement/0003_advance_catalog_counter` adds `[placement].[AdvanceCatalogCounter]`. A3.3c-1 granted the runtime `EXECUTE` on it; A3.3c-2a revokes that, and the runtime reaches it only through `[placement].[InsertAttempt]` (below). Either way the runtime holds no `UPDATE` on `[placement].[CatalogCounter]` and none on `[unit].[Attempt]`'s range columns (Addendum 10 C5). It is the only way to advance the counter or change an attempt's range. Until A3.3c-2a the runtime's `INSERT` on `[unit].[Attempt]` could still insert an attempt with a nonempty range without advancing the counter; the insert procedure replaces that grant. Called once inside a unit's transaction, it advances the counter by the unit's catalog count n and sets the attempt's one-shot range (`CatalogCount = n`, `CatalogFirst` = the old value + 1), returning the first version in its `@catalogFirst bigint OUTPUT` parameter, never as a result set (a caller runs it with `ExecuteNonQuery`, reads the first version from `@catalogFirst`, treats `NULL` as a failure, and ignores any result set: a trigger on either table can return one, which a caller reading the first result would take for the allocation), and refuses a call outside a transaction, n < 1, a missing counter row, or an attempt that is missing, already has a range or is sealed. A committed but unsealed ledger-only attempt (0 and `NULL`, no `Seal` row) cannot be told apart from a fresh one, so the procedure cannot refuse it; it is serialized against settlement, which holds an update lock on the attempt row from its read of the range through its seal insert, so an advance waits and then refuses the sealed attempt. No new grant: settlement already reads the row it locks. Each step is decided by its `OUTPUT` row, and both postconditions are read back after both writes with locking reads in the same batch, because an `INSTEAD OF` trigger can make `OUTPUT` report an update that never happened and a trigger on the attempt could move the counter after its step; any refusal or difference `THROW`s, and `XACT_ABORT` rolls the transaction back, so, on the verified schema with no DML trigger, no version is consumed (0003's own header says so without that qualification; see the A3.3c-2a boundary below). The procedure reaches both tables by ownership chaining, which holds only while `[placement]` and `[unit]` have one owner: both first scripts create their schema `AUTHORIZATION [dbo]`. Never change either schema's owner; `CatalogCounterTests.ThePlacementAndUnitSchemas_KeepOneOwner_SoTheProcedureChains` fails if one changes, and `CatalogCounterTests.TheRuntimeIdentity_AdvancesOnlyThroughTheProcedure` runs it through `[placement].[InsertAttempt]` under exactly the runtime's grants and refuses a direct `EXEC` of the advance, a direct attempt insert and every direct `UPDATE` or `DELETE` of the counter and the range. Since A3.3c-2a a unit reaches it only through its attempt insert; the catalog commit refusal still refuses every catalog unit, just before COMMIT. `placement/0003`'s own header predates A3.3c-2a and is partly stale; see [write placement](write-placement.md#a33c-2a-implementation-attempt-insert-procedure-refusal-kept).

**A3.3c-2a runtime needs: the attempt insert procedure.** `placement/0004_insert_attempt` adds `[placement].[InsertAttempt]`. The runtime gets `EXECUTE` on it and loses `INSERT` on `[unit].[Attempt]` and `EXECUTE` on `[placement].[AdvanceCatalogCounter]`, so it has no way left to give a committed attempt a range: no `UPDATE`, no `INSERT`, and no `EXECUTE` on the advance. The procedure inserts the attempt with an empty range and, for a catalog count n of at least 1, allocates its range in the same call through the advance; it reaches the attempt, the advance and the counter by ownership chaining. It returns `@attemptSeq` and `@catalogFirst` as `OUTPUT` parameters, both `NULL` until every check passes (`@catalogFirst` stays `NULL` when n is 0): a caller runs it with `ExecuteNonQuery`, ignores any result set and treats a `NULL` `@attemptSeq` as a failure. It refuses a call outside a transaction (51011), a `NULL` or negative count (51012), an insert its `OUTPUT` does not confirm (51013), an allocation that returns no first version (51014), a row that does not read back as asked (51015), a duplicate attempt id (the primary key) and every refusal of the advance, and rolls the whole transaction back under `XACT_ABORT`, so, on the verified schema, nothing is consumed. Two calls in one transaction with different ids are allowed; one attempt per unit is the unit's rule. `InsertAttemptTests.TheRuntimeIdentity_InsertsAttemptsOnlyThroughTheProcedure` runs it under exactly these grants and is denied a direct attempt insert and a direct `EXEC` of the advance.

**Supported boundary: no DML triggers on any table in `[unit]` or `[placement]`.** The guarantees above (no version consumed by a refused or rolled-back unit, an allocated range that follows the counter) hold on that verified schema only. `ALTER` or `CONTROL` on a table is enough to create a DML trigger on it (held by its owner, `db_owner`, `db_ddladmin`, or any principal granted `ALTER` or `CONTROL` on the table or its schema), and neither implies `ALTER` on the procedures, so the rule is enforced outside them: verification and the activation check below, and a runtime that never holds `ALTER` or `CONTROL` on any `[unit]` or `[placement]` table. The read-backs are defense in depth against some triggers, not a guarantee against all: a trigger that moves the counter during a ledger-only insert, or before the advance takes its baseline, goes undetected, because catching it would need every ledger-only insert to take C. If one ran, the counter would pass versions no sealed range covers, and the watermark and recovery would stay closed on that gap ([write placement](write-placement.md#watermarks-and-lossy-restore)). `VerifyAsync` reports any trigger in these schemas, enabled or disabled, as `SchemaShapeMismatch`, and the write-activation check in #167 is to refuse enabled DML triggers.

Upgrade offline, never with writers running:

1. Drain and stop every writer (no unit in flight).
2. Migrate with the migrator identity (applies `placement/0004_insert_attempt`).
3. With the migrator identity, grant the new procedure and revoke both old grants together:

   ```sql
   GRANT EXECUTE ON OBJECT::[placement].[InsertAttempt] TO [runtime];
   REVOKE INSERT ON OBJECT::[unit].[Attempt] FROM [runtime];
   REVOKE EXECUTE ON OBJECT::[placement].[AdvanceCatalogCounter] FROM [runtime];
   ```

4. Only then start or activate writers on the new code.

The grant change belongs to that one stop, migrate, start sequence. There is no mixed-version window: the old code cannot run under the new grants (its direct attempt insert is denied, so every commit is a 503), the new code needs the new grant, and an old build refuses the migrated database anyway (`VerifyAsync` reports it `Ahead`: its history holds `placement/0004`, which the old build does not know). So redeploying the previous build is not a rollback once the migration has run: rolling back after migration needs a compatible forward fix, or a separately planned database restore and recovery ([write placement](write-placement.md#watermarks-and-lossy-restore)).

Nothing checks these grants at run time yet. A write activation (A3.4c) must refuse a runtime identity that still holds `INSERT`, `UPDATE` or `DELETE` on `[unit].[Attempt]`, `UPDATE` on `[placement].[CatalogCounter]`, `EXECUTE` on `[placement].[AdvanceCatalogCounter]`, or `ALTER` or `CONTROL` on any `[unit]` or `[placement]` table, and refuse any enabled DML trigger on those tables ([#167](https://github.com/brendankowitz/fhir-federation-service/issues/167), a write prerequisite). The runtime must never hold `ALTER` or `CONTROL` on any `[unit]` or `[placement]` table, directly or through its schema: either is enough to create a trigger on it. The grant script above gives none; nothing in the table lists it, because the table lists only what is granted.

**A3.3a runtime needs.** The commit bookkeeping tables are insert-only for the runtime; the only `UPDATE` is the chain head's compare-and-set, and nothing is ever deleted (settling inserts a `Seal` row rather than removing membership). `AttemptTablesTests.TheRuntimeIdentity_CanDoExactlyTheGrantedDml` holds the runtime to these grants, every other `UPDATE` and every `DELETE` refused.

**A3.2 runtime needs.** The unit of work adds one grant, `SELECT` on `[unit].[Activation]`:
- F is a `HOLDLOCK` read of `[unit].[Activation]`, the first runtime read of that row, so A3.2 adds that `SELECT` (A3.1 grants nothing on it);
- K is `sp_getapplock` with `@LockOwner = 'Transaction'`, which every database user may execute through `public`;
- nothing new is read or written on any table.

`UnitOfWorkTests.TheRuntimeIdentity_OpensAndCommitsUnits_WithTheDocumentedGrants` runs units under exactly the documented grants: A3.1's alone are refused F, and since A3.3a A3.2's are refused too, because every unit reads its keys' latest attempt and seal after K.

The ledger never stores replay facts unencrypted: `[ledger].[Intent].[Facts]` holds them sealed by an `IReplayFactProtector` (authenticated encryption bound to L, the pinned target in `[TargetShardAlias]`, `[TargetGeneration]` and `[TargetEpoch]`, and the key version, which `[FactsKeyVersion]` records). There is no production protector yet, so the ledger store refuses to start; replay key custody awaits a ruling.

The ledger trusts outcomes, not session settings. A claim is decided by the row its `INSERT … OUTPUT` returns, never by a row count, so `NOCOUNT` cannot mislead it. After writing the identities it confirms, with one aggregate row in the same transaction, that exactly the expected identity keys exist under L; otherwise it fails and nothing commits, so a nonzero `SET ROWCOUNT` cannot leave a truncated barrier. A read is refused unless its stored identities are exactly those the sealed facts recompute, so a truncated read is unavailable, never a smaller set.

A runtime identity without `SELECT` on the history fails either way:

- without `VIEW DEFINITION` on `[control]` either, it cannot see the table, so it reads as an unmigrated database and verification fails with `Pending`; the message names the missing grant as a possible cause;
- with `VIEW DEFINITION` on `[control]`, it sees the table, and reading it fails with `SqlException` 229 (permission denied).

## Applock and timeout

`MigrateAsync` opens its own connection with `Pooling=false`, `ConnectRetryCount=0` and `Enlist=false`, whatever the caller's connection string says, so closing it always ends the session and a dropped connection is never silently replaced by a new session that does not hold the lock. The runner never joins an ambient `System.Transactions` transaction: inside a caller's `TransactionScope`, each script still commits in the runner's own transaction, and the scope's rollback does not undo it; `VerifyAsync` also opens its connection with `Enlist=false`. `ConnectRetryCount=0` also turns off SqlClient's retry of a failed open, so the runner retries the open itself: at most three attempts, 1 s and then 3 s apart, and only after a transient error (an unavailable, busy or throttled database: 4060, 40197, 40501, 40613, 49918 to 49920, 10928, 10929; or a network failure or timeout: -2, 233, 10053, 10054, 10060). Cancellation stops it at once. The retry covers only the open, before the lock or any transaction exists; nothing after it is retried. It then takes:

```sql
EXEC sp_getapplock @Resource = 'Ignixa.Federation/migrate', @LockMode = 'Exclusive', @LockOwner = 'Session',
    @LockTimeout = <PlacementMigrationOptions.LockTimeout>, @DbPrincipal = 'db_owner';
```

The lock uses the `db_owner` principal so that only members of `db_owner` can request it; an identity that is not an owner cannot take the lock first and block every migration.

`LockTimeout` defaults to 60 seconds and accepts 1 ms up to `int.MaxValue` ms. A negative return code throws `PlacementMigrationLockException`, whose message names the resource, the timeout and the return code, and says why: -1, another migrator held it for the whole timeout; -2, the request was cancelled; -3, it was a deadlock victim; -999, a parameter or call error. Nothing was read or changed, and the caller may retry. The lock is held while the history is read and every pending script applies, and is released with `sp_releaseapplock` in a `finally`, including after a failure, before the connection closes. Two concurrent migrators therefore serialize: one applies the scripts, and the other then finds nothing pending.

The runner checks with `APPLOCK_MODE` that its session still holds the lock at two points for each script. The first is after the script runs, before its history rows are inserted. The second is after those inserts and immediately before the commit, together with the same transaction, database and transaction-id check that follows the script. The second look matters because a trigger on the history table runs inside the inserts, outside the build gate, and could release the lock (`sp_releaseapplock`) or end or replace the runner's transaction. If the lock is gone at either point, for example because a script or such a trigger released it, the script rolls back without its history row and the run fails with `LockLost`; another migrator could be running, so rerun the migration. If a history-table trigger disturbs the session instead, the run fails with `ScriptChangedSession`; if that trigger ended the runner's transaction, the script and its history rows may already be committed, so inspect and repair by hand.

Each statement of a script waits at most `PlacementMigrationOptions.StatementLockTimeout` for a lock, such as the schema-modification lock an `ALTER TABLE` needs; it defaults to 60 seconds and accepts 1 ms up to `int.MaxValue` ms. A script blocked longer, typically by a writer that was not drained, fails with `SqlException` 1222 and rolls back, rather than holding the applock indefinitely. Drain writers before migrating; this timeout only bounds the damage when that was missed.

## Fail-closed checks

| Failure (`PlacementSchemaFailure`) | Cause | Migrate | Verify |
|---|---|---|---|
| `Drift` | An applied script's name or checksum differs from the embedded one. | Refuses | Refuses |
| `Ahead` | The history has a set, or a version within a set, that this binary does not know. | Refuses | Refuses |
| `BrokenHistory` | A set's history has a gap, or records a later version with a lower or equal `Sequence` than an earlier one. | Refuses | Refuses |
| `ReadCommittedSnapshotOff` | READ_COMMITTED_SNAPSHOT is OFF. It must be ON, the Azure SQL Database default; the migrator never changes it. | Refuses | Refuses |
| `DelayedDurabilityForced` | DELAYED_DURABILITY is FORCED (or not visible). It must be DISABLED, the default, or ALLOWED (#141); the migrator never changes it. | Refuses | Refuses |
| `NonBinaryCollation` | A character column of a table, view, table-valued function or table type in a registered schema is not `_BIN2`. | Refuses, before any script or before the offending script commits | Refuses |
| `NotMigrator` | The identity is not a member of `db_owner`, which this runner requires of a migrator. | Refuses | — |
| `Pending` | An embedded script is not applied: the database is behind the binary. | Applies it | Refuses |
| `MetadataNotVisible` | A registered schema with applied scripts is missing, or the identity lacks `VIEW DEFINITION` on it. Without the grant the two look the same, so the message names the schema and both remedies: grant `VIEW DEFINITION`, or, if the schema was dropped outside the runner, repair the database. | — | Refuses |
| `ScriptChangedSession` | After a script, or after the history inserts just before the commit, the session's transaction count, transaction state, database or transaction id is not what the runner set up. | Refuses the script; with a count of 0 or a changed transaction id its work may already be committed, so inspect and repair by hand | — |
| `LockLost` | After a script runs, or after its history rows are inserted and just before the commit, the session no longer holds the migration applock. | Refuses the script | — |
| `SystemDatabase` | The server reports (`SELECT DB_NAME()`) that the session is in `master`, `model`, `msdb` or `tempdb`. Made straight after the connection opens, after the connection-string check. | Refuses, before anything else | Refuses, before anything else |
| `SchemaShapeMismatch` | A fully applied database's registered schemas differ from the clean-install manifest: an object, column, key, index, constraint, module or type was added, dropped or changed outside the scripts, a schema is spelled differently, or the identity cannot resolve something the catalog lists. Also the history table, when the columns verification reads from it differ from the manifest's. The message lists the first five differences, expected against found. | — | Refuses: the history table before its rows are read, everything else after every other check |

All of these throw `PlacementSchemaException` with the `Kind` above. For scripts that keep the transaction rule, a refusal never leaves a script committed without its history row, and never partial DDL: the refused script, or a script that fails part-way, rolls back with its history row. A Migrate refusal or failure after some scripts of the same run have committed leaves those scripts committed and recorded; rerunning applies the rest. A refusal before any script, and every `VerifyAsync` call, changes nothing.

A connection lost while a script commits is the exception to "failed means rolled back": the `SqlException` cannot say whether the commit, with its history row, reached the server. Read the history again, with `VerifyAsync` or by rerunning `MigrateAsync` (which applies only what is still pending), rather than assume the script failed.

### What verification proves

`VerifyAsync` proves the applied history and the rules above: every embedded script is applied, by id and checksum, in order, and nothing else is; READ_COMMITTED_SNAPSHOT is on; delayed durability is not FORCED; and every character column in a registered schema is `_BIN2`. It then proves the registered schemas, as the verifying identity sees them, have exactly the shape a clean install of this binary's scripts produces ([#97](https://github.com/brendankowitz/fhir-federation-service/issues/97)) in the properties listed below, and refuses any difference in the compared properties with `SchemaShapeMismatch`. A change to a property it does not compare passes.

The expected shape is `src/Ignixa.Federation.Placement.Sql/schema-manifest.json`, checked in and embedded in the assembly. For each set it lists, by name and type, every object in the schema and its parts:

- tables: each column's type, collation, identity, computed definition, `SPARSE`, `ROWGUIDCOL`, `FILESTREAM` and masked flags and nullability, and the column order; each index's kind, uniqueness, key columns and their direction, included columns in their declared order, filter, disabled state, and the options that change behaviour (`IGNORE_DUP_KEY`, and row and page locks turned off);
- legacy bindings: a rule (`sp_bindrule`) or a standalone default (`CREATE DEFAULT` with `sp_bindefault`) bound to a column changes what it accepts or inserts, even when the rule or default lives outside the registered schemas. No clean install has one, so the manifest records none: the binding is read into the column's spelling (`... NOT NULL BOUND RULE [dbo].[Positive]` for the owner) and refused, whether or not the verifying identity can resolve its name. A default constraint on the column is not a binding;
- check, default and foreign key constraints: their definition as SQL Server normalizes it, and whether they are disabled or untrusted (`NOCHECK`);
- views, procedures, functions and triggers: their text, and whether a trigger is disabled;
- user-defined types and table types, sequences and synonyms, by name and type.

It does not compare:

- permissions and ownership;
- statistics, and the index options that do not change results (`OPTIMIZE_FOR_SEQUENTIAL_KEY`, `STATISTICS_NORECOMPUTE`);
- storage options: fill factor, padding, compression, partitioning and filegroups;
- sequence properties, alias-type definitions, and indexes and constraints on table types;
- `NOT FOR REPLICATION` on identity columns, triggers and constraints, and module options such as `EXECUTE AS` or schema binding beyond what the definition text shows;
- extended properties, XML schema collections, and the details of full-text, XML and spatial indexes;
- column encryption (Always Encrypted), and the definition of a dynamic data masking function: whether a column is masked is compared, so adding or removing a mask is refused, but changing one mask function for another passes;
- temporal and ledger-table settings, and change tracking;
- database-level and DDL triggers;
- row-level security predicates: a security policy in a registered schema is compared only as an object, and one in another schema is not seen at all, even when it binds a table here;
- anything else outside the registered schemas.

Verification reads fail closed:

- **Order.** The checks run in this order: system database, READ_COMMITTED_SNAPSHOT, delayed durability, the history table's shape, the applied history, metadata visibility, exact collations, then the full shape. The history table is compared first, on the columns verification reads from it (`Set`, `Version`, `Name`, `Sha256`, `Sequence`), so drift there is a `SchemaShapeMismatch` rather than a failed query. A history table that is missing, or hidden from an identity with neither `SELECT` on it nor `VIEW DEFINITION` on `[control]`, is not compared: the history read reports `Pending` and names the missing grant, as before. An identity with `VIEW DEFINITION` but no `SELECT` still fails reading the rows with SQL error 229.
- **Unresolved is different.** A value the identity cannot resolve is read as a marker in its place, never dropped: a column whose type it cannot see (an alias type in a schema it holds no permission on) reads as `(unresolved type: user_type_id N)`, and likewise for a constraint's or index's column, a foreign key's referenced table, a constraint's parent table, a column's bound rule or standalone default (the binding is refused whether or not its name resolves) and a trigger's state. The marker never matches the manifest, so the column or part is refused.
- **Spelling.** Each schema is found by id and its name compared ordinally, so on a case-insensitive catalog a schema re-created as `[Placement]` is refused (`[placement] (SCHEMA) name: expected 'placement', found 'Placement'`) rather than read as `placement`. A missing registered schema never reaches the shape comparison: the metadata visibility check reports it as `MetadataNotVisible`, because an identity without `VIEW DEFINITION` on a schema cannot tell it from a missing one, and the message names the schema. The shape's "expected, not found" lines cover objects inside a schema the identity can see.
- **Count backstop.** For each schema the reader also counts the catalog's objects, using the read's own predicates, and every column on every object in the schema, and refuses any gap between those counts and what it read (`[set] (SCHEMA) object count: ...` or `column count: ...`). The object count catches a row the read lost; the column count also catches objects whose columns the read does not read, such as CLR table-valued functions. Both counts read the same catalog views as the read, so neither sees an object hidden from the identity by an object-level `DENY` (see [Identities and grants](#identities-and-grants)). Objects flagged `is_ms_shipped`, for example by `sp_MS_marksystemobject`, are read like any other, so one added to a registered schema is refused as found but not in the manifest.

The manifest is generated, never edited by hand. Each set records its last script's id and a SHA-256 over all of its scripts (each id and checksum, in order), and the catalog refuses to load (`MigrationCatalogException`) when any of a set's scripts differs, so adding or changing a script without regenerating the manifest fails every build's tests rather than verification in production. The tie is per set: a script that alters another set's schema leaves that set's tie intact, and only the container test `SchemaShapeTests.TheEmbeddedSchemaManifest_MatchesACleanInstall` catches it. That test migrates an empty database and fails when the manifest differs from what it reads, naming the first differences and the first differing line; it also refuses any system-named constraint, whose generated name would differ in every install, and any schema the reader cannot fully resolve.

Every pull request that adds or changes a migration script regenerates `schema-manifest.json` in the same pull request. Without Docker, take it from CI:

1. push the script; the Placement SQL workflow fails. Its container tests run whenever the build succeeds, even after the unit tests fail on the manifest's tie, and the freshness test writes the clean install's manifest to `IGNIXA_SCHEMA_MANIFEST_OUT`;
2. download the failed run's `schema-manifest` artifact (kept for seven days), for example `gh run download <run-id> --name schema-manifest`;
3. replace `src/Ignixa.Federation.Placement.Sql/schema-manifest.json` with it, review the diff object by object against the script, and commit it.

With Docker, regenerate it locally instead:

```sh
IGNIXA_UPDATE_SCHEMA_MANIFEST=1 dotnet test --project test/Ignixa.Federation.Tests.PlacementSql/Ignixa.Federation.Tests.PlacementSql.csproj -c Release --filter-method "*SchemaManifest*"
```

In PowerShell, set `$env:IGNIXA_UPDATE_SCHEMA_MANIFEST = "1"` first. The test rewrites the file and fails, so the run is never mistaken for a pass; review the diff, commit it, and rerun without the variable. Migration does not check the shape: it trusts the history, and the deployment's verification afterwards catches any difference.

## Upgrade order

An older binary refuses a database that is ahead of it (`Ahead`), and a newer binary refuses to serve a database that is behind it (`Pending`). Deploy in this order:

1. stop or drain writers, so no script waits on their locks;
2. run the migration with the migrator identity;
3. start the new version, which verifies with the runtime identity before it serves.

P1a has no rolling-upgrade support. Never migrate on host startup.

### Upgrading to the activation gate (A3.4a)

`unit/0004_activation_gate` closes the gate, and **a migrated database stays `Closed` until A3.4c**. Its activation row has no pins, seal key floor, incarnation or approval, and `CK_Activation_Open` refuses `Open` without them, so no A3.4a path can reopen it: reopening needs A3.4c's evidenced recovery and approval. While it is closed, every unit's fence F refuses with the payload-free 503, so no placement write, read or settlement runs. Writes are off today, so this closes nothing in use.

What the script does to the row it finds, in the script's one transaction with its history row:

- **`Open`:** sets `Closed` and `GateVersion` to 1 (0 + 1), and inserts one `[unit].[GateTransition]` row of kind `MigrationClose` carrying the activation, with no recovery and no evidence digest. Every other column keeps its value; `PublishedWatermark` now means the reconciled prefix.
- **Already `Closed`:** unchanged, `GateVersion` 0, and no transition row: the gate does not move.
- **No row:** no row and no transition. The activation is later bootstrapped `Closed` by the recovery identity (A3.4a-2).

`[unit].[Publication]` is created empty either way, and `CK_Activation_Open` is added `WITH CHECK` after the close, so it validates the closed row. With it come three pair CHECKs, `CK_Activation_Recovery`, `CK_Activation_Approval` and `CK_Activation_Incarnation`: the active recovery and its phase, the approval's id and digest, and the incarnation's server and creation time are each present together or absent together, on any row. Like `CK_Activation_Open` they use only `IS NULL` and `IS NOT NULL`, because a CHECK passes when it is UNKNOWN. The first `ALTER` holds a schema-modification lock on `[unit].[Activation]` to the end of the script, which excludes every unit's shared F.

Upgrade offline:

1. Drain and stop every writer and every unit (no transaction holds F). If one is missed, the script waits at most `StatementLockTimeout` for its lock and then rolls back with nothing changed.
2. Migrate with the migrator identity. There is no grant to add or revoke: the runtime keeps exactly its grants (see [Permission sets](#permission-sets)).
3. Verify with the runtime identity, then start the new build. Every unit is refused with 503 until A3.4c reopens the gate.

An older build refuses the migrated database (`Ahead`: its history holds `unit/0004`), so redeploying the previous build is not a rollback, and nothing reopens the gate in between.

## Running the tests

From the repository root:

```sh
dotnet test --project test/Ignixa.Federation.Placement.Sql.UnitTests/Ignixa.Federation.Placement.Sql.UnitTests.csproj -c Release
dotnet test --project test/Ignixa.Federation.Tests.PlacementSql/Ignixa.Federation.Tests.PlacementSql.csproj -c Release
```

The second needs Docker. It starts one SQL Server container (`mcr.microsoft.com/mssql/server:2025-CU2-ubuntu-24.04`, pinned by digest) on a loopback port, and each test creates its own database with the case-insensitive collation `SQL_Latin1_General_CP1_CI_AS` and READ_COMMITTED_SNAPSHOT ON, unless the test is about the opposite. The identity tests use contained database users that hold exactly the grants above. To regenerate the schema manifest, see [What verification proves](#what-verification-proves).

## What only Azure can prove

The container tests use SQL authentication against SQL Server on Linux. These need an Azure SQL Database run:

- Microsoft Entra and managed identities for the migrator and the runtime, and that the grants above are sufficient for them. Entra authentication, such as a managed identity, needs SqlClient's separate Azure authentication package, `Microsoft.Data.SqlClient.Extensions.Azure` (the 8.0.x line matches SqlClient 8.0.0), which P1b adds and pins;
- failover: a session applock is lost when the session is, so a migrator that loses its connection mid-migration must be rerun, and the history must show only fully committed scripts;
- point-in-time and geo restore, after which the restored database's history is verified like any other;
- Blob immutability for the placement evidence, which this project does not touch;
- for the unit of work (A3.2): that F and every K application lock are lost with the session on failover, so an in-flight unit ends rolled back or with an unknown COMMIT, never half-locked; that a unit's restart after failover takes F against the same activation row; and the deadlock and lock-timeout behaviour under Azure SQL's resource governance;
- the manifest's normalized text (constraint and module definitions, type names) on Azure SQL Database: it is generated and proven only on the container engine, so an Azure engine that normalizes a definition differently would refuse a correctly migrated database with `SchemaShapeMismatch`;
- Azure automatic tuning: its `CREATE_INDEX` and `DROP_INDEX` options add and drop indexes outside the runner, which verification refuses, stopping every host. Turn them off on the placement database: `ALTER DATABASE CURRENT SET AUTOMATIC_TUNING (CREATE_INDEX = OFF, DROP_INDEX = OFF);`
- for the ledger (A3.1): that `[ledger].[Intent]`'s claim stays unique across a failover (a claim whose commit outcome is unknown is re-read, never retried as new), that a restored database's ledger rows still open with the replay keys of their key versions, and the runtime grants above under an Entra identity. These are Hazel's HA drills; the container tests prove SQL Server behaviour only.
