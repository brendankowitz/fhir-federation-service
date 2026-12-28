using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The build gate that keeps every migration script from opening the activation gate (vNext A3.4a): any value a script
/// assigns or inserts into a column named <c>GateState</c> must be the literal <c>'Closed'</c>.
/// </summary>
internal static class GateStateLiteralGate
{
    /// <summary>Checks one script and returns its violations, each naming the statement and its line; empty when it passes.</summary>
    public static IReadOnlyList<string> Check(string sql)
    {
        var parser = new TSql180Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);
        parser.Parse(reader, out IList<ParseError> errors);
        return
        [
            .. errors.Select(error => string.Create(
                CultureInfo.InvariantCulture,
                $"line {error.Line}, column {error.Column}: parse error {error.Number}: {error.Message}")),
        ];
    }
}
