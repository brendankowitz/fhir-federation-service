using System.Text;
using Microsoft.Extensions.Primitives;

namespace Ignixa.Federation.Api.Writes;

/// <summary>
/// The <c>Idempotency-Key</c> request header every write must carry (vNext V4, required from V1 so the contract does not
/// change when the ledger arrives). Per the IETF Idempotency-Key draft (revision 07, section 2.1) its value is an
/// RFC 8941 Item of type String: a quoted string of printable ASCII, with <c>\"</c> and <c>\\</c> as its only escapes.
/// </summary>
/// <remarks>
/// Stricter than the draft where it is silent: exactly one header field, no parameters, and 1 to 255 characters once
/// unescaped. Spaces around the quoted string are allowed, as RFC 8941 parsing allows. The key is never logged.
/// </remarks>
internal static class IdempotencyKey
{
    /// <summary>The header name.</summary>
    public const string HeaderName = "Idempotency-Key";

    private const int MaxLength = 255;

    /// <summary>Why a request's key was refused.</summary>
    internal enum Problem
    {
        /// <summary>The key was accepted.</summary>
        None,

        /// <summary>No header was sent.</summary>
        Missing,

        /// <summary>The header was repeated, or is not a valid key.</summary>
        Invalid,
    }

    /// <summary>Reads the key from the request's header values.</summary>
    /// <param name="values">Every value of <see cref="HeaderName"/> the request carried.</param>
    /// <param name="key">The unescaped key when the result is <see cref="Problem.None"/>; otherwise <see langword="null"/>.</param>
    /// <returns><see cref="Problem.None"/>, or why the key was refused.</returns>
    public static Problem Read(StringValues values, out string? key)
    {
        key = null;
        if (values.Count == 0)
        {
            return Problem.Missing;
        }

        if (values.Count != 1 || values[0] is not { } raw)
        {
            return Problem.Invalid;
        }

        string text = raw.Trim(' ');
        if (text.Length < 2 || text[0] != '"' || text[^1] != '"')
        {
            return Problem.Invalid;
        }

        var decoded = new StringBuilder(text.Length);
        for (int i = 1; i < text.Length - 1; i++)
        {
            char c = text[i];
            if (c == '\\')
            {
                // Only \" and \\ are escapes; anything else, or a backslash before the closing quote, is not a String.
                if (i + 1 >= text.Length - 1 || text[i + 1] is not ('"' or '\\'))
                {
                    return Problem.Invalid;
                }

                decoded.Append(text[++i]);
            }
            else if (c is < ' ' or > '~' or '"')
            {
                return Problem.Invalid;
            }
            else
            {
                decoded.Append(c);
            }
        }

        if (decoded.Length is 0 or > MaxLength)
        {
            return Problem.Invalid;
        }

        key = decoded.ToString();
        return Problem.None;
    }
}
