using System.Diagnostics.CodeAnalysis;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// Control-flow signal from <see cref="SnapshotPayloadWriter"/> that the payload would exceed its byte limit. Each codec
/// classifies it as its too-large outcome; it carries no input data and never leaves a codec.
/// </summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors",
    Justification = "Internal control-flow signal classified by the snapshot codecs; it carries no input data.")]
internal sealed class SnapshotPayloadTooLargeException : Exception;
