using System.Text;
using Ignixa.Federation.Core.Execution.Includes;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Execution.References;
using Ignixa.Federation.Core.UnitTests.Shards;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Execution.Includes.IncludeFixture;

namespace Ignixa.Federation.Core.UnitTests.Execution.Includes;

public sealed class ForwardIncludeFitTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    public async Task Each_owner_measures_its_final_request_before_the_first_fetch(int postSlack, int getSlack)
    {
        ShardRegistry registry = ShardRegistry.Create(
            [TestShards.East(), TestShards.West().WithProfile(GetOnly.Name)], [TestShards.MicrosoftFhirServer, GetOnly]);
        var client = new FakeShardClient();
        client.ServeIds(East, Pat(East, "first"));
        client.ServeIds(West);
        var measured = new List<ShardSearchRequest>();
        bool Fits(ShardSearchRequest request)
        {
            measured.Count.ShouldBe(client.Calls.Count);
            measured.Add(request);
            request.PageSize.ShouldBe(1);
            int limit = request.Shard == East
                ? Encoding.UTF8.GetByteCount("_id=first&_count=1") + postSlack
                : Encoding.UTF8.GetByteCount("/fhir/Patient?_id=second,third&_count=1") + getSlack;
            return request.WireBytes(registry) <= limit;
        }

        Task<IncludeResult> Run() => Resolver(client, registry, maxIncludesPerPage: 1, fits: Fits).ResolveAsync(
            [Obs("o1", "Patient/first"), Obs(West, "w1", "Patient/second"), Obs(West, "w2", "Patient/third"),
             Obs(West, "w3", "Patient/second")], ObservationSubject);

        if (postSlack == 0 && getSlack == 0)
        {
            IncludeResult result = await Run();
            result.Outcomes.ShouldBeEmpty();
            result.Rendered().ShouldBe(["east/Patient/first@1"]);
            measured.Select(r => r.Method).ShouldBe([ShardSearchMethod.PostSearch, ShardSearchMethod.Get]);
        }
        else
        {
            var refusal = await Should.ThrowAsync<ForwardIncludeRequestTooLargeException>(Run);
            refusal.Message.ShouldNotContain("first");
            refusal.Message.ShouldNotContain("second");
            measured.Select(r => r.Shard).ShouldBe(postSlack < 0 ? [East] : [East, West]);
            client.Calls.Count.ShouldBe(measured.Count - 1);
        }

        for (int i = 0; i < client.Calls.Count; i++)
        {
            ShardSearchRequest submitted = client.Calls[i].Search.ShouldNotBeNull();
            ShardSearchRequest expected = measured[i];
            submitted.Shard.ShouldBe(expected.Shard);
            submitted.Method.ShouldBe(expected.Method);
            submitted.Type.ShouldBe(expected.Type);
            submitted.Parameters.ShouldBe(expected.Parameters, ignoreOrder: false);
            submitted.PageSize.ShouldBe(expected.PageSize);
        }
    }

    [Fact]
    public async Task Owner_max_count_makes_the_full_id_search_fit_at_the_byte_ceiling()
    {
        var profile = new BackendProfile("NineRows", SupportsPostSearch: true, MaxCount: 9, NextLinkRedemption.RepostToSearch, null);
        ShardRegistry registry = Registry(profile);
        string[] ids = ["a", "b", "c", "d", "e", "f", "g", "h", "i", "j"];
        int ceiling = Encoding.UTF8.GetByteCount($"_id={string.Join(",", ids)}&_count=9");
        var client = new FakeShardClient();
        client.ServeIds(East);
        var measured = new List<ShardSearchRequest>();
        bool Fits(ShardSearchRequest request)
        {
            measured.Add(request);
            return request.WireBytes(registry) <= ceiling;
        }

        await Resolver(client, registry, maxIncludesPerPage: 10, fits: Fits).ResolveAsync(
            [.. ids.Select(id => Obs(id, $"Patient/{id}"))], ObservationSubject);

        ShardSearchRequest checkedRequest = measured.ShouldHaveSingleItem();
        checkedRequest.WireBytes(registry).ShouldBe(ceiling);
        checkedRequest.PageSize.ShouldBe(9);
        ShardSearchRequest submitted = client.Calls.ShouldHaveSingleItem().Search.ShouldNotBeNull();
        submitted.PageSize.ShouldBe(9);
        RequestedIds(submitted).ShouldBe(ids, ignoreOrder: true);
    }

    [Fact]
    public async Task Cancellation_during_measurement_precedes_a_size_refusal()
    {
        var client = new FakeShardClient();
        using var caller = new CancellationTokenSource();
        var resolver = Resolver(client, fits: _ =>
        {
            caller.Cancel();
            return false;
        });

        await Should.ThrowAsync<OperationCanceledException>(() => resolver.ResolveAsync(
            [Obs("o1", "Patient/p")], [ObservationSubject], AllTypes, 1, caller.Token));
        client.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Match_only_and_unauthorized_groups_are_not_measured()
    {
        var client = new FakeShardClient();
        var resolver = Resolver(client, fits: _ => throw new InvalidOperationException("No group needs a request."));
        IncludeResult result = await resolver.ResolveAsync(
            [Obs(East, "o", "Patient/p", "Practitioner/doc"), Pat(East, "p")],
            [ObservationSubject, ObservationPerformer], new HashSet<ResourceType> { Patient },
            0, TestContext.Current.CancellationToken);

        result.Outcomes.ShouldHaveSingleItem().Kind.ShouldBe(IncludeOutcomeKind.UnauthorizedType);
        result.Includes.ShouldBeEmpty();
        client.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Overflow_on_a_new_version_stops_before_measuring_another_group()
    {
        var client = new FakeShardClient();
        client.ServePages(East, TestShards.MicrosoftFhirServer, [Pat(East, "p")], [Pat(East, "p")], [Pat(East, "p", "2")]);
        var measured = new List<ShardId>();
        IncludeResult result = await Resolver(client, maxIncludesPerPage: 1, fits: r =>
        {
            measured.Add(r.Shard);
            return r.Shard == East;
        }).ResolveAsync([Obs("o1", "Patient/p"), Obs(West, "w1", "Patient/p")], ObservationSubject);

        measured.ShouldBe([East]);
        result.Rendered().ShouldBe(["east/Patient/p@1"]);
        result.Outcomes.ShouldHaveSingleItem().Kind.ShouldBe(IncludeOutcomeKind.Truncated);
        result.Fetches.ShouldBe(3);
    }
}
