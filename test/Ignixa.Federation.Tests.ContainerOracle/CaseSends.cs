using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Ignixa.Federation.Tests.ContainerOracle;

/// <summary>
/// Counts the shard sends a gateway request causes, using only .NET's own tracing. A tagged request carries a trace
/// parent and a baggage item naming its case; the host's request activity takes both, and every outgoing HTTP activity
/// started while handling it inherits the baggage, so its sends are counted for the case. The refresher's and the
/// admission's background sends carry no case. (The transport's meter cannot do this: a search request meters its sends
/// against its own budget, not the router's meter.)
/// </summary>
internal static class CaseSends
{
    private const string BaggageKey = "oracle-case";

    private static readonly ConcurrentDictionary<string, int> Counts = new(StringComparer.Ordinal);

    private static readonly ActivityListener Listener = Listen();

    /// <summary>Marks <paramref name="request"/> as the case's, so the sends handling it causes are counted.</summary>
    public static void Tag(HttpRequestMessage request, string caseId)
    {
        _ = Listener;
        string traceParent = $"00-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}-01";
        request.Headers.Add("traceparent", traceParent);
        request.Headers.Add("baggage", $"{BaggageKey}={Uri.EscapeDataString(caseId)}");
        request.Headers.Add("Correlation-Context", $"{BaggageKey}={Uri.EscapeDataString(caseId)}");
    }

    /// <summary>Gets the outgoing HTTP sends counted for <paramref name="caseId"/>.</summary>
    public static int For(string caseId) => Counts.GetValueOrDefault(caseId);

    private static ActivityListener Listen()
    {
        var listener = new ActivityListener
        {
            // The host's request activity and the HTTP client's outgoing activities.
            ShouldListenTo = source => source.Name is "Microsoft.AspNetCore" or "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                if (activity.OperationName == "System.Net.Http.HttpRequestOut" && activity.GetBaggageItem(BaggageKey) is { } caseId)
                {
                    Counts.AddOrUpdate(Uri.UnescapeDataString(caseId), 1, (_, count) => count + 1);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
