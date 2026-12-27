namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The transport settings the prototype shard backend was built with, read from configuration while the host was
/// composed: the deadline of every backend call and the largest response body read per call. A host that reads the same
/// settings again later (such as a policy copy taken at start) compares its values with these to detect a configuration
/// change in between.
/// </summary>
/// <param name="BackendCall">The call deadline, <c>Federation:Timeouts:BackendCall</c>.</param>
/// <param name="MaxResponseBytes">The response body limit per call, <c>Federation:Limits:MaxResponseBytes</c>.</param>
internal sealed record ShardTransportCapture(TimeSpan BackendCall, long MaxResponseBytes);
