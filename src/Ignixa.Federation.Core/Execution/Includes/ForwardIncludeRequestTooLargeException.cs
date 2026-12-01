using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Core.Execution.Includes;

/// <summary>A forward include request exceeds its owner's transport ceiling. Refuse the whole search with 400 <c>too-costly</c>.</summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "A fixed message keeps query text and identifiers out of the refusal.")]
public sealed class ForwardIncludeRequestTooLargeException : Exception
{
    /// <summary>Initializes an identifier-free request-size refusal.</summary>
    public ForwardIncludeRequestTooLargeException()
        : base("A forward include search exceeds the request size limit.")
    {
    }
}
