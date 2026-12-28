using System.Globalization;

namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>Reads the result of an <c>sp_getapplock</c> call, as its batch's one scalar.</summary>
internal static class AppLockResult
{
    /// <summary>Returns the call's result.</summary>
    /// <param name="scalar">The batch's scalar.</param>
    /// <returns>The result code.</returns>
    internal static int? Read(object? scalar) => Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
}
