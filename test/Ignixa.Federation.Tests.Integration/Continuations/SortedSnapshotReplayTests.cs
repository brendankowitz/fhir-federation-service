using System.Globalization;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution.Sorted;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Continuations.SortedCheckpointText;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// Drives the shipped sorted executor over a scripted federation, checkpoints it at every page boundary through the
/// codec, and proves the decoded checkpoint resumes exactly as the in-memory one: same matches in the same order, the
/// same successor checkpoint and the same shard calls.
/// </summary>
public sealed class SortedSnapshotReplayTests
{
    private const int ByteLimit = 8192;
    private const int PageSize = 3;
    private const int FetchBudget = 20;
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ShardId[] Shards = [Id("s0"), Id("s1"), Id("s2"), Id("s3"), Id("s4")];
    private static readonly DateTimeOffset Base = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    // Each shard reports instants at its own offset, so equal instants are equal only in UTC.
    private static readonly TimeSpan[] Offsets =
        [new(5, 30, 0), TimeSpan.FromHours(-8), TimeSpan.Zero, TimeSpan.FromHours(1), new(-3, -30, 0)];

    // Per shard, its backend pages in order: id and instant step. Ids collide across shards ("x"), instants tie across
    // shards (a/f at 1, x/x at 2), s1 and s3 start with empty pages and s0 spans three pages behind a POST search.
    private static readonly (string Id, int Step)[][][] Script =
    [
        [[("a", 1), ("x", 2)], [("b", 3), ("c", 5)], [("d", 8), ("g", 10)]],
        [[], [("x", 2), ("e", 4)]],
        [[("f", 1)]],
        [[]],
        [[("z", 9)]],
    ];

    private static readonly string[] Emission =
        ["s0/a", "s2/f", "s0/x", "s1/x", "s0/b", "s1/e", "s0/c", "s0/d", "s4/z", "s0/g"];

    // Registry order s0..s4: the representative owner states the executor produces at each page boundary.
    private static readonly string[][] Shapes =
    [
        ["search+anchor", "cursor+cycle0", "end+anchor", "end", "search"],
        ["cursor+anchor+cycle0+preceding", "end+anchor", "end+anchor", "end", "search"],
        ["cursor+anchor+cycle1+preceding", "end+anchor", "end+anchor", "end", "end+anchor"],
    ];

    [Theory]
    [InlineData(LastUpdatedSort.Ascending)]
    [InlineData(LastUpdatedSort.Descending)]
    public async Task ExecutorCheckpoint_AtEveryBoundary_ResumesIdenticallyAfterDecode(LastUpdatedSort direction)
    {
        ShardRegistry registry = Registry("unchanged");
        ShardSearchRequest[] plan = Plan(direction);
        SortedPage whole = await ExecuteAsync(new ScriptedShards(direction), registry, plan, direction, 100, null);
        whole.Next.ShouldBeNull();
        whole.Matches.Select(entry => entry.Key.Shard.Value + "/" + entry.Key.Id.Value).ShouldBe(Emission);
        var emitted = new List<string>();
        SortedPage page = await ExecuteAsync(new ScriptedShards(direction), registry, plan, direction, PageSize, null);
        emitted.AddRange(page.Matches.Select(Describe));

        for (int boundary = 0; boundary < Shapes.Length; boundary++)
        {
            SortedContinuation original = page.Next.ShouldNotBeNull();
            original.Streams.Select(Shape).ShouldBe(Shapes[boundary], "boundary " + boundary.ToString(CultureInfo.InvariantCulture));
            new SortedSnapshotCodec(ByteLimit, registry)
                .Encode(new SortedContinuationSnapshot(plan, original), out byte[]? bytes)
                .ShouldBe(SortedSnapshotOutcome.Success);
            byte[] payload = bytes.ShouldNotBeNull();
            payload.AsSpan().IndexOf(ScriptedShards.ResourceMarker).ShouldBe(-1);
            payload.AsSpan().IndexOf(ScriptedShards.VersionMarker).ShouldBe(-1);

            new SortedSnapshotCodec(ByteLimit, Registry("unchanged"))
                .Decode(payload, out SortedContinuationSnapshot? decoded)
                .ShouldBe(SortedSnapshotOutcome.Success);
            SortedContinuationSnapshot restored = decoded.ShouldNotBeNull();
            Describe(restored.Continuation).ShouldBe(Describe(original));
            restored.Streams.Select(Describe).ShouldBe(plan.Select(Describe));

            var fromMemory = new ScriptedShards(direction);
            var fromPayload = new ScriptedShards(direction);
            SortedPage expected = await ExecuteAsync(fromMemory, registry, plan, direction, PageSize, original);
            SortedPage resumed = await ExecuteAsync(
                fromPayload,
                registry,
                restored.Streams,
                restored.Continuation.Direction,
                restored.Continuation.PageSize,
                restored.Continuation);
            Describe(resumed).ShouldBe(Describe(expected));
            fromPayload.Calls.ShouldBe(fromMemory.Calls);
            emitted.AddRange(resumed.Matches.Select(Describe));
            page = resumed;
        }

        page.Next.ShouldBeNull();
        emitted.ShouldBe(whole.Matches.Select(Describe));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("unrelated")]
    [InlineData("credential")]
    [InlineData("reordered")]
    [InlineData("removed")]
    [InlineData("moved")]
    public async Task ExecutorCheckpoint_ResumesOnlyWhileTheParticipatingRegistryIsCurrent(string registryChange)
    {
        const LastUpdatedSort direction = LastUpdatedSort.Ascending;
        ShardRegistry issuing = Registry("unchanged");
        ShardSearchRequest[] plan = Plan(direction);
        SortedPage first = await ExecuteAsync(new ScriptedShards(direction), issuing, plan, direction, PageSize, null);
        SortedPage second = await ExecuteAsync(new ScriptedShards(direction), issuing, plan, direction, PageSize, first.Next);
        SortedContinuation original = second.Next.ShouldNotBeNull();
        new SortedSnapshotCodec(ByteLimit, issuing)
            .Encode(new SortedContinuationSnapshot(plan, original), out byte[]? bytes)
            .ShouldBe(SortedSnapshotOutcome.Success);
        ShardRegistry current = Registry(registryChange);

        SortedSnapshotOutcome outcome = new SortedSnapshotCodec(ByteLimit, current)
            .Decode(bytes.ShouldNotBeNull(), out SortedContinuationSnapshot? decoded);

        if (registryChange is "reordered" or "removed" or "moved")
        {
            outcome.ShouldBe(SortedSnapshotOutcome.Gone);
            decoded.ShouldBeNull();
            return;
        }

        outcome.ShouldBe(SortedSnapshotOutcome.Success);
        SortedContinuationSnapshot restored = decoded.ShouldNotBeNull();
        var fromMemory = new ScriptedShards(direction);
        var fromPayload = new ScriptedShards(direction);
        SortedPage expected = await ExecuteAsync(fromMemory, issuing, plan, direction, PageSize, original);
        SortedPage resumed = await ExecuteAsync(
            fromPayload, current, restored.Streams, direction, restored.Continuation.PageSize, restored.Continuation);
        Describe(resumed).ShouldBe(Describe(expected));
        resumed.Matches.Select(entry => entry.Key.Shard.Value + "/" + entry.Key.Id.Value).ShouldBe(["s0/c", "s0/d", "s4/z"]);
        fromPayload.Calls.ShouldBe(fromMemory.Calls);
    }

    /// <summary>The planned streams, deliberately not in registry order; the POST stream is redeemed by reposting.</summary>
    private static ShardSearchRequest[] Plan(LastUpdatedSort direction) =>
        [Template(4, direction), Template(2, direction), Template(0, direction), Template(3, direction), Template(1, direction)];

    private static ShardSearchRequest Template(int shard, LastUpdatedSort direction) => new(
        Shards[shard],
        Patient,
        [new("_sort", direction == LastUpdatedSort.Ascending ? "_lastUpdated" : "-_lastUpdated"), new("name", "雪")],
        0,
        shard == 0 ? ShardSearchMethod.PostSearch : ShardSearchMethod.Get);

    private static Task<SortedPage> ExecuteAsync(
        IShardClient client,
        ShardRegistry registry,
        IReadOnlyList<ShardSearchRequest> streams,
        LastUpdatedSort direction,
        int size,
        SortedContinuation? resume) =>
        new SortedPageExecutor(client, registry, maxParallelFetches: 1)
            .ExecuteAsync(streams, direction, size, resume, FetchBudget, TestContext.Current.CancellationToken);

    private static ShardRegistry Registry(string change)
    {
        static ShardOptions Shard(string id) => new()
        {
            Id = id,
            Alias = id + "-alias",
            BaseUrl = $"https://{id}.example.test/fhir",
            Profile = "Synthetic",
            Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example.test" },
        };

        var profile = new BackendProfile("Synthetic", SupportsPostSearch: true, 50, NextLinkRedemption.RepostToSearch, null);
        ShardOptions[] shards = [Shard("s0"), Shard("s1"), Shard("s2"), Shard("s3"), Shard("s4")];
        shards[0].Auth = new AuthOptions
        {
            Type = "ClientCredentials",
            TenantId = "synthetic-tenant",
            ClientId = "synthetic-client",
            Resource = "https://fhir.example.test",
            SecretName = change == "credential" ? "ROTATED_TEST_REFERENCE" : "ORIGINAL_TEST_REFERENCE",
        };
        ShardOptions unrelated = Shard("other");
        switch (change)
        {
            case "unrelated":
                unrelated.BaseUrl = "https://unrelated-moved.example.test/fhir";
                break;
            case "moved":
                shards[2].BaseUrl = "https://s2-moved.example.test/fhir";
                break;
        }

        ShardOptions[] ordered = change switch
        {
            "reordered" => [shards[1], shards[0], shards[2], shards[3], shards[4], unrelated],
            "removed" => [shards[0], shards[1], shards[2], shards[4], unrelated],
            _ => [.. shards, unrelated],
        };
        return ShardRegistry.Create(ordered, [profile]);
    }

    private static ShardId Id(string value) => ShardId.Parse(value);

    /// <summary>Serves <see cref="Script"/>, checking every request is the plan's, and logs each call in order.</summary>
    private sealed class ScriptedShards(LastUpdatedSort direction) : IShardClient
    {
        public static ReadOnlySpan<byte> ResourceMarker => "ResourceMarker"u8;

        public static ReadOnlySpan<byte> VersionMarker => "VersionMarker"u8;

        public List<string> Calls { get; } = [];

        public Task<ShardPage> SearchAsync(ShardSearchRequest request, CancellationToken cancellationToken)
        {
            int shard = Array.IndexOf(Shards, request.Shard);
            ShardSearchRequest template = Template(shard, direction);
            if (request.Type != Patient || request.Method != template.Method || request.PageSize < 1
                || !request.Parameters.SequenceEqual(template.Parameters))
            {
                throw new InvalidOperationException("The scripted shard did not receive the plan's search.");
            }

            Calls.Add("search " + Describe(request));
            return Task.FromResult(Page(shard, 0));
        }

        public Task<ShardPage> ContinueAsync(ShardCursor cursor, CancellationToken cancellationToken)
        {
            int shard = Array.IndexOf(Shards, cursor.Shard);
            int page = Enumerable.Range(1, Script[shard].Length - 1).SingleOrDefault(i => Cursor(shard, i) == cursor);
            if (page == 0)
            {
                throw new InvalidOperationException("The scripted shard did not issue this cursor.");
            }

            Calls.Add(string.Create(CultureInfo.InvariantCulture, $"continue {cursor.Shard.Value} {cursor.Target} {cursor.Redemption}"));
            return Task.FromResult(Page(shard, page));
        }

        private static ShardCursor Cursor(int shard, int page) => new(
            Shards[shard],
            Patient,
            string.Create(CultureInfo.InvariantCulture, $"?ct={page}"),
            shard == 0 ? NextLinkRedemption.RepostToSearch : NextLinkRedemption.FollowGet);

        private ShardPage Page(int shard, int page)
        {
            int sign = direction == LastUpdatedSort.Ascending ? 1 : -1;
            ShardEntry[] entries =
            [
                .. Script[shard][page].Select(entry => new ShardEntry(
                    new ResourceKey(Shards[shard], Patient, ResourceId.Parse(entry.Id)),
                    "VersionMarker",
                    Base.AddSeconds(sign * entry.Step).AddTicks(7).ToOffset(Offsets[shard]),
                    "{\"resourceType\":\"Patient\",\"note\":\"ResourceMarker\"}"u8)),
            ];
            return new ShardPage(entries, page + 1 < Script[shard].Length ? Cursor(shard, page + 1) : null, null);
        }
    }
}
