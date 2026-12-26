using System.Collections.Immutable;

namespace Ignixa.Federation.Placement.Sql;

/// <summary>One row of <c>[control].[SchemaMigration]</c>: a script the database records as applied.</summary>
/// <param name="Set">The set the script belongs to.</param>
/// <param name="Version">The script's version within its set.</param>
/// <param name="Name">The script's name, without the version or extension.</param>
/// <param name="Sha256">The checksum recorded when the script was applied.</param>
/// <param name="Sequence">
/// The row's identity value: rows inserted later have larger values, whatever the server clock did. The recorded
/// <c>AppliedAtUtc</c> is information for people only and is not read.
/// </param>
internal sealed record AppliedMigration(string Set, int Version, string Name, ImmutableArray<byte> Sha256, long Sequence);
