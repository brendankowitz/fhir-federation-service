# Placement SQL schema

**Status:** P1a. The migration runner and its checks are implemented; the `unit`, `ledger` and `placement` sets are empty, and no host calls the runner yet.

The placement store keeps its state in one Azure SQL database. Its schema is forward-only: scripts embedded in the binary are applied in a fixed order, each exactly once, and every mismatch between the database and the binary is refused rather than repaired. There are no down scripts, no repair command and no automatic fix.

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
| `unit` | Rowan | Empty. |
| `ledger` | Rowan | Empty. |
| `placement` | Linden | Empty. |

No foreign key crosses sets: a set's objects reference only its own schema, so each owner numbers and evolves their set independently.

**To add a script**, add the next-numbered file to the set's folder. Never edit, rename or renumber an applied script; add a new one instead.

**To add a set**, create its folder and add one line, its name, to `MigrationCatalog.RegisteredSets`, in the position it should run. Its first script creates its schema. The catalog is static: no reflection or assembly scanning discovers sets. Loading fails fast on a malformed file name, a duplicate or missing number, or a script under a folder that is not a registered set.

Each script commits in its own transaction with its history row. Use only DDL that is legal inside a user transaction.

### Batch rule

Each script is one T-SQL batch and must not contain `GO`: the loader rejects any line matching `^\s*GO\s*(\d+)?\s*$`, case-insensitive. `CREATE SCHEMA`, `CREATE PROCEDURE`, `CREATE FUNCTION`, `CREATE VIEW` and `CREATE TRIGGER` must each be the first statement in a batch, so a script that creates one of them contains only that one statement. Anything else may be combined.

The runner sends the script text unchanged. It sends `SET XACT_ABORT ON` as its own command before the script, and the history insert as a separate command after it, all in the script's transaction.

### Checksum rule

The recorded checksum is SHA-256 over the script's UTF-8 bytes after a leading byte-order mark is removed and CRLF and lone CR line endings become LF. A checkout with CRLF line endings therefore hashes the same as one with LF, and `.gitattributes` keeps `Migrations/**/*.sql` at LF regardless. Any other change, even one character, changes the checksum, and both migration and verification refuse it as drift.

## Exact comparison

FHIR ids are case-sensitive; the default collation of a database usually is not. The rule for every set:

> Every character column in our schemas (`control`, and later `unit`, `ledger`, `placement`) declares an explicit `_BIN2` collation (`Latin1_General_100_BIN2`, or `Latin1_General_100_BIN2_UTF8` for varchar). Persisted keys and identity bytes use `varbinary`/`binary`.

Both entry points enforce it through `sys.columns`, `sys.tables` and `sys.schemas`. A `char`, `varchar`, `nchar` or `nvarchar` column in a registered schema whose collation ends in neither `_BIN2` nor `_BIN2_UTF8` fails with `NonBinaryCollation`. Migration checks it before each script commits, so a script that adds a folding column commits nothing. Verification checks the whole schema, so it also catches a column added outside the runner.

## Identities and grants

Two identities use the database. Neither needs a server-level permission.

The **migrator** runs `MigrateAsync` as a deployment step. It creates schemas and therefore must be a member of `db_owner`; the runner checks this first and refuses anyone else with `NotMigrator`.

```sql
ALTER ROLE [db_owner] ADD MEMBER [migrator];
```

The **runtime** identity runs `VerifyAsync` and nothing else here. It needs `SELECT` on the history and `VIEW DEFINITION` on each registered schema that has applied scripts. Without `VIEW DEFINITION`, `sys.columns` silently hides the tables, so the collation check would pass on columns it cannot see; verification refuses with `MetadataNotVisible` instead. READ_COMMITTED_SNAPSHOT is read from the current database's row in `sys.databases`, which every user can see, so it needs no grant.

```sql
GRANT SELECT ON OBJECT::[control].[SchemaMigration] TO [runtime];
GRANT VIEW DEFINITION ON SCHEMA::[control] TO [runtime];
-- When the unit, ledger and placement sets gain scripts, also:
-- GRANT VIEW DEFINITION ON SCHEMA::[unit] TO [runtime];
-- GRANT VIEW DEFINITION ON SCHEMA::[ledger] TO [runtime];
-- GRANT VIEW DEFINITION ON SCHEMA::[placement] TO [runtime];
```

A runtime identity without `SELECT` on the history cannot see the table, so it reads as an unmigrated database and verification fails with `Pending`; the message names the missing grant as a possible cause.

## Applock and timeout

`MigrateAsync` opens its own connection with `Pooling=false`, whatever the caller's connection string says, so closing it always ends the session. It then takes:

```sql
EXEC sp_getapplock @Resource = 'Ignixa.Federation/migrate', @LockMode = 'Exclusive', @LockOwner = 'Session',
    @LockTimeout = <PlacementMigrationOptions.LockTimeout>, @DbPrincipal = 'db_owner';
```

`LockTimeout` defaults to 60 seconds and accepts 1 ms up to `int.MaxValue` ms. A negative return code throws `PlacementMigrationLockException`, which names the resource, the timeout and the return code; the caller may retry. The lock is held while the history is read and every pending script applies, and is released with `sp_releaseapplock` in a `finally`, including after a failure, before the connection closes. Two concurrent migrators therefore serialize: one applies the scripts, and the other then finds nothing pending.

## Fail-closed checks

| Failure (`PlacementSchemaFailure`) | Cause | Migrate | Verify |
|---|---|---|---|
| `Drift` | An applied script's name or checksum differs from the embedded one. | Refuses | Refuses |
| `Ahead` | The history has a set, or a version within a set, that this binary does not know. | Refuses | Refuses |
| `BrokenHistory` | A set's history has a gap, or records a later version as applied before an earlier one. | Refuses | Refuses |
| `ReadCommittedSnapshotOff` | READ_COMMITTED_SNAPSHOT is OFF. It must be ON, the Azure SQL Database default; the migrator never changes it. | Refuses | Refuses |
| `NonBinaryCollation` | A character column in a registered schema is not `_BIN2`. | Refuses the script | Refuses |
| `NotMigrator` | The identity is not a member of `db_owner`. | Refuses | — |
| `Pending` | An embedded script is not applied: the database is behind the binary. | Applies it | Refuses |
| `MetadataNotVisible` | The identity lacks `VIEW DEFINITION` on a schema with applied scripts. | — | Refuses |

A refusal changes nothing. All of these throw `PlacementSchemaException` with the `Kind` above. A script that fails part-way rolls back with its history row, so no partial DDL remains, and the scripts before it stay committed. `VerifyAsync` only reads.

## Upgrade order

An older binary refuses a database that is ahead of it (`Ahead`), and a newer binary refuses to serve a database that is behind it (`Pending`). Deploy in this order:

1. stop or drain writers;
2. run the migration with the migrator identity;
3. start the new version, which verifies with the runtime identity before it serves.

P1a has no rolling-upgrade support. Never migrate on host startup.

## Running the tests

From the repository root:

```sh
dotnet test --project test/Ignixa.Federation.Placement.Sql.UnitTests/Ignixa.Federation.Placement.Sql.UnitTests.csproj -c Release
dotnet test --project test/Ignixa.Federation.Tests.PlacementSql/Ignixa.Federation.Tests.PlacementSql.csproj -c Release
```

The second needs Docker. It starts one SQL Server container (`mcr.microsoft.com/mssql/server:2025-CU2-ubuntu-24.04`, pinned by digest) on a loopback port, and each test creates its own database with the case-insensitive collation `SQL_Latin1_General_CP1_CI_AS` and READ_COMMITTED_SNAPSHOT ON, unless the test is about the opposite. The identity tests use contained database users that hold exactly the grants above.

## What only Azure can prove

The container tests use SQL authentication against SQL Server on Linux. These need an Azure SQL Database run:

- Microsoft Entra and managed identities for the migrator and the runtime, and that the grants above are sufficient for them;
- failover: a session applock is lost when the session is, so a migrator that loses its connection mid-migration must be rerun, and the history must show only fully committed scripts;
- point-in-time and geo restore, after which the restored database's history is verified like any other;
- Blob immutability for the placement evidence, which this project does not touch.
