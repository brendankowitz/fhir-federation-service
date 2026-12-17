namespace Ignixa.Federation.Tests.Topology.Fixtures;

/// <summary>One gateway response in walk order, exactly as received: the status and the raw body text.</summary>
internal sealed record ObservedPage(int Status, string Body);
