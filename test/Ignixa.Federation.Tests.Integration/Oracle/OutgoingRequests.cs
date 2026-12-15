using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;

namespace Ignixa.Federation.Tests.Integration.Oracle;

/// <summary>
/// Every outgoing HTTP request this process starts, read from .NET's own HttpClient diagnostics
/// (<c>System.Net.Http.HttpRequestOut.Start</c>), with the bearer credential its sender attached. Each gateway under test
/// sends with its own synthetic credential, so a request is attributed to the gateway that sent it without touching the
/// product. Subscribed once for the process, before the first request it must see.
/// </summary>
internal sealed class OutgoingRequests : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private const string StartEvent = "System.Net.Http.HttpRequestOut.Start";

    private readonly ConcurrentQueue<(string? Credential, Uri Uri)> _sent = new();

    private OutgoingRequests()
    {
    }

    public static OutgoingRequests Instance { get; } = Subscribe();

    /// <summary>
    /// Whether a sender using <paramref name="credential"/> sent <paramref name="authority"/> the catalog's Patient replay
    /// probe: a Patient search sorted by <c>_lastUpdated</c>.
    /// </summary>
    public bool SentReplayProbe(string credential, string authority) =>
        _sent.Any(sent => sent.Credential == credential
            && string.Equals(sent.Uri.Authority, authority, StringComparison.OrdinalIgnoreCase)
            && sent.Uri.AbsolutePath.EndsWith("/Patient", StringComparison.Ordinal)
            && sent.Uri.Query.Contains("_sort=_lastUpdated", StringComparison.Ordinal));

    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener value)
    {
        if (value.Name == "HttpHandlerDiagnosticListener")
        {
            value.Subscribe(this);
        }
    }

    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Key == StartEvent
            && value.Value?.GetType().GetProperty("Request", BindingFlags.Instance | BindingFlags.Public)?.GetValue(value.Value) is HttpRequestMessage { RequestUri: { IsAbsoluteUri: true } uri } request)
        {
            _sent.Enqueue((request.Headers.Authorization?.Parameter, uri));
        }
    }

    void IObserver<DiagnosticListener>.OnCompleted()
    {
    }

    void IObserver<DiagnosticListener>.OnError(Exception error)
    {
    }

    void IObserver<KeyValuePair<string, object?>>.OnCompleted()
    {
    }

    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error)
    {
    }

    private static OutgoingRequests Subscribe()
    {
        var requests = new OutgoingRequests();
        DiagnosticListener.AllListeners.Subscribe(requests);
        return requests;
    }
}
