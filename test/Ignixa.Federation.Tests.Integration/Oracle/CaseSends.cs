using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Ignixa.Federation.Tests.Integration.Oracle;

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

    /// <summary>
    /// Starts one execution of a case and returns its correlation key: unique to this execution, shared only by the pages
    /// it requests, so another execution of the same case (another scenario, or a rerun) can never add to its count.
    /// </summary>
    public static string NewExecution(string caseId) => $"{caseId}#{Guid.NewGuid():N}";

    /// <summary>Marks <paramref name="request"/> as the execution's, so the sends handling it causes are counted for it.</summary>
    public static void Tag(HttpRequestMessage request, string execution)
    {
        _ = Listener;
        string traceParent = $"00-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}-01";
        request.Headers.Add("traceparent", traceParent);
        request.Headers.Add("baggage", $"{BaggageKey}={Uri.EscapeDataString(execution)}");
        request.Headers.Add("Correlation-Context", $"{BaggageKey}={Uri.EscapeDataString(execution)}");
    }

    /// <summary>Gets the outgoing HTTP sends counted for <paramref name="execution"/>.</summary>
    public static int For(string execution) => Counts.GetValueOrDefault(execution);

    private static ActivityListener Listen()
    {
        var listener = new ActivityListener
        {
            // The host's request activity and the HTTP client's outgoing activities.
            ShouldListenTo = source => source.Name is "Microsoft.AspNetCore" or "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                if (activity.OperationName == "System.Net.Http.HttpRequestOut" && activity.GetBaggageItem(BaggageKey) is { } execution)
                {
                    Counts.AddOrUpdate(Uri.UnescapeDataString(execution), 1, (_, count) => count + 1);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
