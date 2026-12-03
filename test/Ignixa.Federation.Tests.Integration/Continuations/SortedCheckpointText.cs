using System.Globalization;
using Ignixa.Federation.Core.Execution.Sorted;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// Lossless text forms of sorted checkpoint state, so tests compare every field (instants with their offsets, exact
/// requests, cursors and cycle state) with one assertion and a readable diff.
/// </summary>
internal static class SortedCheckpointText
{
    public static string Describe(SortedContinuation continuation) =>
        Invariant($"{continuation.Type.Value} {continuation.Direction} {continuation.PageSize} | ")
        + string.Join(" | ", continuation.Streams.Select(Describe));

    public static string Describe(SortedStreamContinuation owner)
    {
        string input = owner switch
        {
            { IsExhausted: true } => "end",
            { Search: { } search } => "search " + Describe(search),
            { Cursor: { } cursor } => Invariant($"cursor {cursor.Shard.Value}/{cursor.Type.Value} {cursor.Target} {cursor.Redemption}"),
            _ => throw new InvalidOperationException("A live owner has a search or a cursor."),
        };
        string anchor = owner.LastEmitted is { } emitted
            ? Invariant($"after {emitted.Key.Shard.Value}/{emitted.Key.Type.Value}/{emitted.Key.Id.Value}@{emitted.LastUpdated:O}")
            : "unanchored";
        string preceding = owner.PreviousPageLastUpdated is { } instant ? Invariant($"preceding {instant:O}") : "no preceding";
        return Invariant(
            $"{owner.Shard.Value}: {input}, {anchor}, cycle {owner.CycleState.SavedFingerprint:X16}/{owner.CycleState.Power}/{owner.CycleState.Steps}, {preceding}");
    }

    public static string Describe(ShardSearchRequest request) =>
        Invariant($"{request.Shard.Value}/{request.Type.Value} {request.Method} count {request.PageSize} ")
        + string.Join('&', request.Parameters.Select(occurrence => occurrence.Key + "=" + occurrence.Value));

    public static string Describe(ShardEntry entry) =>
        Invariant($"{entry.Key.Shard.Value}/{entry.Key.Id.Value}@{entry.LastUpdated:O}");

    public static string Describe(SortedPage page) =>
        string.Join(", ", page.Matches.Select(Describe))
        + (page.Next is { } next ? " => " + Describe(next) : " => end")
        + Invariant($" ({page.Fetches} fetches)");

    /// <summary>The representative state of one owner: its input kind and which evidence it carries.</summary>
    public static string Shape(SortedStreamContinuation owner) =>
        (owner.IsExhausted ? "end" : owner.Search is not null ? "search" : "cursor")
        + (owner.LastEmitted is null ? string.Empty : "+anchor")
        + (owner.CycleState.SavedFingerprint is null ? string.Empty : Invariant($"+cycle{owner.CycleState.Steps}"))
        + (owner.PreviousPageLastUpdated is null ? string.Empty : "+preceding");

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
