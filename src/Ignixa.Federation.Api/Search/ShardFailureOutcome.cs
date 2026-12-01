using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Api.Search;

/// <summary>The whole-request outcome of a needed owner's failure on the search surface.</summary>
/// <remarks>
/// <para>
/// The executor reports a call it stopped at its own deadline as a timeout. Any other failed call carries the client's
/// exception as its cause, and the HTTP transport's classified failure is a <see cref="ShardCallException"/> there. Only a
/// classification the transport attributed to the same owner speaks for it: the owner's call deadline is 504, and its open
/// circuit, which refused this attempt without sending it (an earlier attempt may already have reached the owner), is
/// 503. Everything else is 502: another status, a malformed or oversized answer, a contract violation, and a cause
/// attributed to another owner or to none.
/// </para>
/// <para>
/// Acquiring the owner's credential is an upstream dependency of the call, but it never reached the owner. A
/// <see cref="ShardCredentialException"/> names no shard, so it speaks for the owner only as the failed call's direct cause,
/// where the executors put the owner's own client exception: its <see cref="ShardCredentialFailure.TimedOut"/> is a 504 that
/// says the owner could not be authorized in time, and any other credential failure is 502. One found deeper is 502.
/// The call deadline also covers credential acquisition, so a credential that does not arrive before it surfaces as the
/// owner's call timeout (did not respond in time); "could not be authorized in time" is only the provider's own timeout.
/// </para>
/// <para>
/// The outcome names the owner only by its registry alias. It never carries the cause's message, status, address or type.
/// The request's own stop (its cost or deadline budget, or the caller) is decided before this and outranks it.
/// </para>
/// </remarks>
internal static class ShardFailureOutcome
{
    /// <summary>Builds the outcome for a needed owner's failure.</summary>
    /// <param name="failure">The owner's failure, after the request budget found no stop of its own.</param>
    /// <param name="alias">The owner's registry alias, the only part of it the outcome names.</param>
    /// <returns>A 504, 503 or 502 <c>OperationOutcome</c> with fixed text.</returns>
    public static IResult For(ShardFailureException failure, string alias) =>
        failure.Reason == ShardFailureReason.Timeout
            ? TimedOut(alias)
            : IsOwnCredentialTimeout(failure)
            ? SearchOutcome.Error(StatusCodes.Status504GatewayTimeout, "timeout", $"Shard {alias} could not be authorized in time.")
            : CallFailure(failure) switch
            {
                ShardCallFailure.Timeout => TimedOut(alias),
                ShardCallFailure.CircuitOpen => SearchOutcome.Unavailable($"Shard {alias} is temporarily unavailable."),
                _ => SearchOutcome.Error(StatusCodes.Status502BadGateway, "exception", $"Shard {alias} failed."),
            };

    private static IResult TimedOut(string alias) =>
        SearchOutcome.Error(StatusCodes.Status504GatewayTimeout, "timeout", $"Shard {alias} did not respond in time.");

    // The credential exception carries no shard, so only the position the executors give the owner's own client exception,
    // the direct cause of a failed call, attributes it.
    private static bool IsOwnCredentialTimeout(ShardFailureException failure) =>
        failure is { Reason: ShardFailureReason.Failed, InnerException: ShardCredentialException { Failure: ShardCredentialFailure.TimedOut } };

    // Executors wrap the client's exception directly. Walking the whole chain also finds it under a further wrapper;
    // attribution, not depth, decides whether it speaks for this owner, so the first transport failure found is the answer.
    private static ShardCallFailure? CallFailure(ShardFailureException failure)
    {
        if (failure.Reason != ShardFailureReason.Failed)
        {
            return null;
        }

        for (Exception? cause = failure.InnerException; cause is not null; cause = cause.InnerException)
        {
            if (cause is ShardCallException call)
            {
                return call.Shard == failure.Shard ? call.Failure : null;
            }
        }

        return null;
    }
}
