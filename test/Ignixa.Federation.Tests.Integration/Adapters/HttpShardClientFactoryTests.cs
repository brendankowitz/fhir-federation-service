using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;
using Ignixa.Federation.Shards.UnitTests.Http;
using Microsoft.AspNetCore.Http;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Adapters;

public sealed class HttpShardClientFactoryTests
{
    [Fact]
    public async Task RetryAndContinuation_ChargeEverySend_AndOnlyConsumedBodies()
    {
        await using var rig = new AdapterRig();
        SearchCapabilities view = await AdmitAsync(rig);
        var factory = new HttpShardClientFactory(rig.Router);
        string first = Searchsets.Page(rig.East.BaseUrl + "/Patient?_count=1", rig.East.BaseUrl + "/Patient?ct=next");
        string next = Searchsets.Page(null, null, null, Searchsets.Entry(Searchsets.Patient("p1")));
        int attempts = 0;
        rig.Override = (_, request) => request.Target switch
        {
            "/fhir/Patient?_count=1" => Interlocked.Increment(ref attempts) == 1
                ? ScriptedResponse.Status(503, "unconsumed error body") : ScriptedResponse.Json(first),
            "/fhir/Patient?ct=next" => ScriptedResponse.Json(next),
            _ => null,
        };
        int before = rig.East.Requests.Count;
        using RequestBudget budget = AdapterRig.Budget(calls: 3, token: TestContext.Current.CancellationToken);
        IShardClient client = factory.CreateClient(view, budget);
        var ambient = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        ambient.HttpContext.Request.Headers.Authorization = "Bearer inbound-token-must-not-leave";
        ambient.HttpContext.Request.Headers["X-Federation-Caller"] = "inbound-identity";
        try
        {
            ShardPage page = await client.SearchAsync(rig.Search(), budget.Token);
            ShardPage continued = await client.ContinueAsync(page.Next!, budget.Token);
            continued.Entries.Single().Key.ShouldBe(rig.Key());
        }
        finally
        {
            ambient.HttpContext = null;
        }

        budget.BackendCalls.ShouldBe(3);
        (client is IDisposable).ShouldBeFalse();
        budget.ResponseBytes.ShouldBe(first.Length + next.Length); // these fixtures are ASCII
        rig.East.Requests.Count.ShouldBe(before + 3);
        rig.West.Requests.Count.ShouldBe(6);
        foreach (RecordedRequest wire in rig.East.Requests.Skip(before))
        {
            wire.HeaderValues("Authorization").ShouldBe(["Bearer synthetic-token"]);
            wire.HeaderValues("X-Federation-Caller").ShouldBeEmpty();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exhaustion_RefusesTheRetryOrContinuationBeforeItSends(bool retry)
    {
        await using var rig = new AdapterRig();
        SearchCapabilities view = await AdmitAsync(rig);
        rig.Override = (_, request) => request.Target == "/fhir/Patient?_count=1"
            ? retry ? ScriptedResponse.Status(503)
                : ScriptedResponse.Json(Searchsets.Page(rig.East.BaseUrl + "/Patient?_count=1", rig.East.BaseUrl + "/Patient?ct=next"))
            : null;
        using RequestBudget budget = AdapterRig.Budget(calls: 1, token: TestContext.Current.CancellationToken);
        IShardClient client = new HttpShardClientFactory(rig.Router).CreateClient(view, budget);
        int before = rig.East.Requests.Count;

        RequestTooCostlyException failure = await Should.ThrowAsync<RequestTooCostlyException>(async () =>
        {
            ShardPage first = await client.SearchAsync(rig.Search(), budget.Token);
            await client.ContinueAsync(first.Next!, budget.Token);
        });

        failure.Resource.ShouldBe(BudgetResource.BackendCalls);
        budget.BackendCalls.ShouldBe(1);
        rig.East.Requests.Count.ShouldBe(before + 1);
    }

    [Fact]
    public async Task ConcurrentRequestViews_DoNotShareBudgets_OrChargeBackgroundDiscovery()
    {
        await using var rig = new AdapterRig();
        SearchCapabilities view = await AdmitAsync(rig);
        var factory = new HttpShardClientFactory(rig.Router);
        using RequestBudget eastBudget = AdapterRig.Budget(calls: 1, token: TestContext.Current.CancellationToken);
        using RequestBudget westBudget = AdapterRig.Budget(calls: 1, token: TestContext.Current.CancellationToken);
        IShardClient east = factory.CreateClient(view, eastBudget);
        IShardClient west = factory.CreateClient(view, westBudget);

        await Task.WhenAll(
            east.SearchAsync(rig.Search(), eastBudget.Token),
            west.SearchAsync(rig.Search(1), westBudget.Token),
            rig.RefreshAsync());

        eastBudget.BackendCalls.ShouldBe(1);
        westBudget.BackendCalls.ShouldBe(1);
        eastBudget.ResponseBytes.ShouldBe(Searchsets.Page(rig.East.BaseUrl + "/Patient?_count=1").Length);
        westBudget.ResponseBytes.ShouldBe(Searchsets.Page(rig.West.BaseUrl + "/Patient?_count=1").Length);
    }

    [Fact]
    public async Task SameConfigurationFromAnotherRegistry_CannotBorrowTheRouter()
    {
        await using var rig = new AdapterRig();
        SearchCapabilities own = await AdmitAsync(rig);
        await using var duplicate = new AdapterRig(registry: rig.CreateRegistry());
        SearchCapabilities foreign = await AdmitAsync(duplicate);
        foreign.Registry.Version.ShouldBe(own.Registry.Version);
        using RequestBudget budget = AdapterRig.Budget(token: TestContext.Current.CancellationToken);
        var factory = new HttpShardClientFactory(rig.Router);
        int before = rig.Credentials.Calls;

        Should.Throw<ArgumentException>(() => factory.CreateClient(foreign, budget));

        rig.Credentials.Calls.ShouldBe(before);
        budget.BackendCalls.ShouldBe(0);
        await factory.CreateClient(own, budget).SearchAsync(rig.Search(), budget.Token);
        budget.BackendCalls.ShouldBe(1);
    }

    [Fact]
    public async Task Sizing_IsPure_AndPreservesEscapesRepeatedOccurrencesAndCount()
    {
        const string ExactTarget = "/fhir/Patient?given=a%20b&given=a%20b&_count=1";
        await using var rig = new AdapterRig(new ShardRequestLimits(ExactTarget.Length, 1));
        var factory = new HttpShardClientFactory(rig.Router);
        var exact = new ShardSearchRequest(rig.Key().Shard, AdapterRig.Patient,
            [new("given", "a%20b"), new("given", "a%20b")], 1, ShardSearchMethod.Get);
        var oversized = new ShardSearchRequest(rig.Key().Shard, AdapterRig.Patient,
            [new("given", "a%20b"), new("given", "a%20bx")], 1, ShardSearchMethod.Get);

        factory.FitsSearchRequest(exact).ShouldBeTrue();
        factory.FitsSearchRequest(oversized).ShouldBeFalse();
        factory.FitsSearchRequest(exact).ShouldBeTrue();
        rig.Credentials.Calls.ShouldBe(0);
        rig.East.Requests.ShouldBeEmpty();
        rig.West.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ByteLimit_StopsDuringReading_NotAfterTheWholeSearchBody()
    {
        await using var rig = new AdapterRig();
        SearchCapabilities view = await AdmitAsync(rig);
        string body = Searchsets.Page(rig.East.BaseUrl + "/Patient?_count=1") + new string(' ', 100_000);
        rig.Override = (_, _) => ScriptedResponse.Json(body);
        using RequestBudget budget = AdapterRig.Budget(bytes: 1, token: TestContext.Current.CancellationToken);
        IShardClient client = new HttpShardClientFactory(rig.Router).CreateClient(view, budget);

        var failure = await Should.ThrowAsync<RequestTooCostlyException>(() => client.SearchAsync(rig.Search(), budget.Token));

        failure.Resource.ShouldBe(BudgetResource.ResponseBytes);
        budget.BackendCalls.ShouldBe(1);
        budget.ResponseBytes.ShouldBeGreaterThan(1);
        budget.ResponseBytes.ShouldBeLessThan(body.Length);
    }

    internal static async Task<SearchCapabilities> AdmitAsync(AdapterRig rig)
    {
        await rig.StartAsync();
        return (await new PrototypeCapabilityAdmissionSource(rig.Router, rig.Refresher)
            .TryAdmitAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull().Capabilities;
    }
}
