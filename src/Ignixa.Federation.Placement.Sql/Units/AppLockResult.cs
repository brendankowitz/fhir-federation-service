namespace Ignixa.Federation.Placement.Sql.Units;

/// <summary>Reads the result of an <c>sp_getapplock</c> call, as its batch's one scalar.</summary>
internal static class AppLockResult
{
    /// <summary>Returns the call's result code, or null when there is none.</summary>
    /// <param name="scalar">The batch's scalar.</param>
    /// <returns>
    /// The result code when <paramref name="scalar"/> is an <see cref="int"/>; null for a null, a <see cref="DBNull"/> or any
    /// other value, which a caller must refuse. Never 0 (acquired) for a missing result.
    /// </returns>
    internal static int? Read(object? scalar) => scalar is int result ? result : null;
}
