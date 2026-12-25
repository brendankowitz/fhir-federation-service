using System.Globalization;

namespace Ignixa.Federation.Core.Configuration;

/// <summary>Parses a configuration key as a collection index.</summary>
public static class ConfigurationIndex
{
    /// <summary>
    /// Parses <paramref name="key"/> as a collection index: one or more ASCII digits and nothing else. Unlike
    /// <see cref="int.TryParse(string?, NumberStyles, IFormatProvider?, out int)"/> alone, this refuses keys such as <c>5\0</c>
    /// (a trailing NUL is accepted by the parser), so a key that is not a plain index is never treated or echoed as one.
    /// </summary>
    /// <param name="key">The configuration key.</param>
    /// <param name="index">The index when the key is one; otherwise 0.</param>
    /// <returns><see langword="true"/> when the key is a plain index that fits in an <see cref="int"/>.</returns>
    public static bool TryParse(string? key, out int index)
    {
        index = 0;
        return !string.IsNullOrEmpty(key) && key.All(char.IsAsciiDigit)
            && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }
}