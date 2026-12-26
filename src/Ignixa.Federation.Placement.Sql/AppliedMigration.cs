using System.Collections.Immutable;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>One row of <c>[control].[SchemaMigration]</c>: a script the database records as applied.</summary>
/// <param name="Set">The set the script belongs to.</param>
/// <param name="Version">The script's version within its set.</param>
/// <param name="Name">The script's name, without the version or extension.</param>
/// <param name="Sha256">The checksum recorded when the script was applied.</param>
/// <param name="AppliedAtUtc">When the script's transaction inserted the row, in UTC.</param>
internal sealed record AppliedMigration(string Set, int Version, string Name, ImmutableArray<byte> Sha256, DateTime AppliedAtUtc);
