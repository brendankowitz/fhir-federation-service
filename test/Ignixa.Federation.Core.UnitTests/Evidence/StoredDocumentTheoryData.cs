using System.Text;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>
/// Negative decode cases, each a reason and the stored bytes: written as text, or with a raw byte no string can hold.
/// </summary>
public sealed class StoredDocumentTheoryData : TheoryData<string, byte[]>
{
    /// <summary>Adds a case whose stored bytes are <paramref name="text"/> in UTF-8.</summary>
    public void Add(string reason, string text) => Add(reason, Encoding.UTF8.GetBytes(text));

    /// <summary>The ASCII <paramref name="text"/> with one raw byte inserted after the first <paramref name="after"/>.</summary>
    internal static byte[] WithRawByte(string text, string after, byte value)
    {
        int at = text.IndexOf(after, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0, after);
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        int split = at + after.Length;
        return [.. bytes[..split], value, .. bytes[split..]];
    }
}
