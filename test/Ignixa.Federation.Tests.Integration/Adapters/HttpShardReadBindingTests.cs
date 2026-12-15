using System.Text;
using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.UnitTests.Http;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Adapters;

public sealed class HttpShardReadBindingTests
{
    private const string Resource = " \n{ \"id\" : \"p1\", \"resourceType\" : \"Patient\", \"active\":true, \"name\":[{\"text\":\"caf\\u00e9\"}] }\r\n";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Found_PreservesCheckedBytes_AndContactsOnlyTheOwner(int owner)
    {
        await using var rig = new AdapterRig();
        var binding = new HttpShardReadBinding(rig.Router);
        rig.Override = (_, _) => ScriptedResponse.Json(Resource, contentLocation: "https://untrusted.example/Patient/wrong");
        using RequestBudget budget = AdapterRig.Budget(bytes: Encoding.UTF8.GetByteCount(Resource), token: TestContext.Current.CancellationToken);

        ShardReadResult result = await binding.ReadAsync(rig.Registry, rig.Key(owner), budget, budget.Token);

        result.Entry.ShouldNotBeNull().Key.ShouldBe(rig.Key(owner));
        result.Entry.Resource.ToArray().ShouldBe(Encoding.UTF8.GetBytes(Resource));
        budget.BackendCalls.ShouldBe(1);
        budget.ResponseBytes.ShouldBe(Encoding.UTF8.GetByteCount(Resource));
        LoopbackFhirServer selected = owner == 0 ? rig.East : rig.West;
        LoopbackFhirServer other = owner == 0 ? rig.West : rig.East;
        other.Requests.ShouldBeEmpty();
        RecordedRequest request = selected.Requests.ShouldHaveSingleItem();
        request.Target.ShouldBe("/fhir/Patient/p1");
        request.HeaderValues("Authorization").ShouldBe(["Bearer synthetic-token"]);
        request.HeaderValues("X-Federation-Caller").ShouldBeEmpty();
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    public async Task AbsentOrDeleted_UsesTheTypedResult_WithoutConsumingTheErrorBody(int status)
    {
        await using var rig = new AdapterRig();
        rig.Override = (_, _) => ScriptedResponse.Status(status, "backend-only detail");
        using RequestBudget budget = AdapterRig.Budget(token: TestContext.Current.CancellationToken);

        ShardReadResult result = await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token);

        result.ShouldBeSameAs(status == 404 ? ShardReadResult.NotFound : ShardReadResult.Gone);
        budget.BackendCalls.ShouldBe(1);
        budget.ResponseBytes.ShouldBe(0);
        rig.East.Requests.ShouldHaveSingleItem();
        rig.West.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(503)]
    [InlineData(302)]
    public async Task BackendFailure_IsSanitizedAndNamesOnlyTheOwner(int status)
    {
        await using var rig = new AdapterRig();
        rig.Override = (_, _) => status == 302
            ? ScriptedResponse.Redirect(rig.West.BaseUrl + "/Patient/p1")
            : ScriptedResponse.Status(status, "backend-only detail");
        using RequestBudget budget = AdapterRig.Budget(token: TestContext.Current.CancellationToken);

        ShardFailureException failure = await Should.ThrowAsync<ShardFailureException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));

        failure.Shard.ShouldBe(rig.Key().Shard);
        failure.Reason.ShouldBe(ShardFailureReason.Failed);
        failure.InnerException.ShouldBeNull(); // no backend status or transport detail crosses this boundary
        failure.ToString().ShouldNotContain("backend-only");
        failure.ToString().ShouldNotContain(rig.East.BaseUrl);
        budget.BackendCalls.ShouldBe(status == 503 ? 2 : 1);
        budget.ResponseBytes.ShouldBe(0);
        rig.West.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ShardCredentialFailure.InvalidConfiguration, ShardFailureReason.Failed)]
    [InlineData(ShardCredentialFailure.SecretUnavailable, ShardFailureReason.Failed)]
    [InlineData(ShardCredentialFailure.TokenUnavailable, ShardFailureReason.Failed)]
    [InlineData(ShardCredentialFailure.InvalidToken, ShardFailureReason.Failed)]
    [InlineData(ShardCredentialFailure.TimedOut, ShardFailureReason.Timeout)]
    public async Task CredentialFailure_IsSanitizedAndNamesOnlyTheOwner(
        ShardCredentialFailure credentialFailure, ShardFailureReason expectedReason)
    {
        await using var rig = new AdapterRig();
        var credentialException = new ShardCredentialException(credentialFailure);
        credentialException.Data["detail"] = "synthetic-credential-only-detail";
        rig.Credentials.Acquire = _ => ValueTask.FromException<string>(credentialException);
        using RequestBudget budget = AdapterRig.Budget(token: TestContext.Current.CancellationToken);

        var failure = await Should.ThrowAsync<ShardFailureException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(1), budget, budget.Token));

        failure.Shard.ShouldBe(rig.Key(1).Shard);
        failure.Reason.ShouldBe(expectedReason);
        failure.InnerException.ShouldBeNull();
        failure.Data.Count.ShouldBe(0);
        failure.ToString().ShouldNotContain("synthetic-credential-only-detail");
        budget.Checkpoint();
        budget.BackendCalls.ShouldBe(0);
        budget.ResponseBytes.ShouldBe(0);
        rig.East.Requests.ShouldBeEmpty();
        rig.West.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ShardCredentialFailure.TokenUnavailable)]
    [InlineData(ShardCredentialFailure.TimedOut)]
    public async Task CredentialFailure_AfterCallerCancellation_PreservesTheCallerStop(ShardCredentialFailure credentialFailure)
    {
        await using var rig = new AdapterRig();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using RequestBudget budget = AdapterRig.Budget(token: caller.Token);
        rig.Credentials.Acquire = async _ =>
        {
            await caller.CancelAsync();
            throw new ShardCredentialException(credentialFailure);
        };

        var stop = await Should.ThrowAsync<OperationCanceledException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));

        stop.CancellationToken.ShouldBe(caller.Token);
        budget.BackendCalls.ShouldBe(0);
        budget.ResponseBytes.ShouldBe(0);
        rig.East.Requests.ShouldBeEmpty();
        rig.West.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ShardCredentialFailure.SecretUnavailable)]
    [InlineData(ShardCredentialFailure.TimedOut)]
    public async Task CredentialFailure_AfterRequestDeadline_PreservesTheDeadlineStop(ShardCredentialFailure credentialFailure)
    {
        await using var rig = new AdapterRig();
        var clock = new RequestClock();
        using var budget = new RequestBudget(new LimitOptions(), new TimeoutOptions { Request = TimeSpan.FromSeconds(30) },
            1, clock, TestContext.Current.CancellationToken);
        rig.Credentials.Acquire = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            return ValueTask.FromException<string>(new ShardCredentialException(credentialFailure));
        };

        await Should.ThrowAsync<RequestDeadlineExceededException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));

        budget.BackendCalls.ShouldBe(0);
        budget.ResponseBytes.ShouldBe(0);
        rig.East.Requests.ShouldBeEmpty();
        rig.West.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ShardCredentialFailure.TokenUnavailable)]
    [InlineData(ShardCredentialFailure.TimedOut)]
    public async Task CredentialFailure_AfterBudgetExhaustion_PreservesTheCostStop(ShardCredentialFailure credentialFailure)
    {
        await using var rig = new AdapterRig();
        using RequestBudget budget = AdapterRig.Budget(bytes: 1, token: TestContext.Current.CancellationToken);
        rig.Credentials.Acquire = _ =>
        {
            // Another operation sharing the request can exhaust its budget while credentials are being acquired.
            Should.Throw<RequestTooCostlyException>(() => budget.OnResponseBytesConsumed(2));
            return ValueTask.FromException<string>(new ShardCredentialException(credentialFailure));
        };

        var stop = await Should.ThrowAsync<RequestTooCostlyException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));

        stop.Resource.ShouldBe(BudgetResource.ResponseBytes);
        budget.BackendCalls.ShouldBe(0);
        budget.ResponseBytes.ShouldBe(2);
        rig.East.Requests.ShouldBeEmpty();
        rig.West.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CredentialProviderProgrammingException_PropagatesUnchanged()
    {
        await using var rig = new AdapterRig();
        var expected = new InvalidOperationException("synthetic provider programming defect");
        rig.Credentials.Acquire = _ => ValueTask.FromException<string>(expected);
        using RequestBudget budget = AdapterRig.Budget(token: TestContext.Current.CancellationToken);

        var failure = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));

        failure.ShouldBeSameAs(expected);
        budget.BackendCalls.ShouldBe(0);
        budget.ResponseBytes.ShouldBe(0);
        rig.East.Requests.ShouldBeEmpty();
        rig.West.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("""{"resourceType":"Patient","id":"other"}""")]
    [InlineData("""{"resourceType":"Observation","id":"p1"}""")]
    [InlineData("""{"resourceType":"Patient","id":"p1"} {"resourceType":"Patient","id":"p1"}""")]
    public async Task UncheckedBody_NeverBecomesAFoundEntry(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        await using var rig = new AdapterRig();
        rig.Override = (_, _) => ScriptedResponse.Json(body);
        using RequestBudget budget = AdapterRig.Budget(token: TestContext.Current.CancellationToken);

        ShardFailureException failure = await Should.ThrowAsync<ShardFailureException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));

        failure.Shard.ShouldBe(rig.Key().Shard);
        failure.Reason.ShouldBe(ShardFailureReason.ContractViolation);
        failure.InnerException.ShouldBeNull();
        budget.ResponseBytes.ShouldBe(body.Length);
        rig.East.Requests.ShouldHaveSingleItem();
        rig.West.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task BackendTimeout_IsAnOwnerTimeout_NotARequestBudgetStop()
    {
        await using var rig = new AdapterRig(callTimeout: TimeSpan.FromMilliseconds(500));
        rig.Override = (_, _) => ScriptedResponse.Stall();
        using RequestBudget budget = AdapterRig.Budget(token: TestContext.Current.CancellationToken);

        ShardFailureException failure = await Should.ThrowAsync<ShardFailureException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));

        failure.Shard.ShouldBe(rig.Key().Shard);
        failure.Reason.ShouldBe(ShardFailureReason.Timeout);
        budget.Checkpoint();
    }

    [Fact]
    public async Task OpenCircuit_IsSharedAcrossRequests_AndDoesNotSendOrCharge()
    {
        await using var rig = new AdapterRig();
        rig.Override = (server, _) => server == rig.East ? ScriptedResponse.Status(503) : null;
        var binding = new HttpShardReadBinding(rig.Router);
        for (int i = 0; i < 2; i++)
        {
            using RequestBudget failing = AdapterRig.Budget(token: TestContext.Current.CancellationToken);
            await Should.ThrowAsync<ShardFailureException>(async () => await binding.ReadAsync(rig.Registry, rig.Key(), failing, failing.Token));
            failing.BackendCalls.ShouldBe(2);
        }

        using RequestBudget trip = AdapterRig.Budget(token: TestContext.Current.CancellationToken);
        await Should.ThrowAsync<ShardReadCircuitOpenException>(async () => await binding.ReadAsync(rig.Registry, rig.Key(), trip, trip.Token));
        trip.BackendCalls.ShouldBe(1); // fifth attempt opens the circuit; its retry is refused

        using RequestBudget blocked = AdapterRig.Budget(token: TestContext.Current.CancellationToken);
        var failure = await Should.ThrowAsync<ShardReadCircuitOpenException>(
            async () => await binding.ReadAsync(rig.Registry, rig.Key(), blocked, blocked.Token));
        failure.Shard.ShouldBe(rig.Key().Shard);
        blocked.BackendCalls.ShouldBe(0);
        rig.East.Requests.Count.ShouldBe(5);
        (await binding.ReadAsync(rig.Registry, rig.Key(1), blocked, blocked.Token)).Entry.ShouldNotBeNull();
        blocked.BackendCalls.ShouldBe(1);
    }

    [Fact]
    public async Task RetryBudget_IsARequestStop_NotAShardFailure()
    {
        await using var rig = new AdapterRig();
        rig.Override = (_, _) => ScriptedResponse.Status(503);
        using RequestBudget budget = AdapterRig.Budget(calls: 1, token: TestContext.Current.CancellationToken);

        var stop = await Should.ThrowAsync<RequestTooCostlyException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));

        stop.Resource.ShouldBe(BudgetResource.BackendCalls);
        budget.BackendCalls.ShouldBe(1);
        rig.East.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ByteBudget_StopsDuringReading_NotAfterAnEntryWasBuffered()
    {
        await using var rig = new AdapterRig();
        string body = Resource + new string(' ', 100_000);
        rig.Override = (_, _) => ScriptedResponse.Json(body);
        using RequestBudget budget = AdapterRig.Budget(bytes: 1, token: TestContext.Current.CancellationToken);

        var stop = await Should.ThrowAsync<RequestTooCostlyException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));

        stop.Resource.ShouldBe(BudgetResource.ResponseBytes);
        budget.BackendCalls.ShouldBe(1);
        budget.ResponseBytes.ShouldBeGreaterThan(1);
        budget.ResponseBytes.ShouldBeLessThan(body.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellation_StaysCancellationBeforeSendOrDuringResponse(bool duringResponse)
    {
        await using var rig = new AdapterRig();
        rig.Override = (_, _) => ScriptedResponse.Stall();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using RequestBudget budget = AdapterRig.Budget(token: caller.Token);
        if (!duringResponse)
        {
            await caller.CancelAsync();
        }

        Task<ShardReadResult> read = new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token).AsTask();
        if (duringResponse)
        {
            await AdapterRig.UntilAsync(() => read.IsCompleted || rig.East.Requests.Count == 1, TestContext.Current.CancellationToken);
            await caller.CancelAsync();
        }

        var stop = await Should.ThrowAsync<OperationCanceledException>(() => read);
        stop.CancellationToken.ShouldBe(caller.Token);
        budget.BackendCalls.ShouldBe(duringResponse ? 1 : 0);
        rig.West.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task RequestDeadline_StaysATypedRequestStop()
    {
        await using var rig = new AdapterRig();
        rig.Override = (_, _) => ScriptedResponse.Stall();
        using var budget = new RequestBudget(new LimitOptions(), new TimeoutOptions { Request = TimeSpan.FromMilliseconds(500) },
            1, TimeProvider.System, TestContext.Current.CancellationToken);

        await Should.ThrowAsync<RequestDeadlineExceededException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, rig.Key(), budget, budget.Token));
    }

    [Fact]
    public async Task ForeignRegistryWithMatchingIdsAndVersion_CannotReadThroughThisRouter()
    {
        await using var rig = new AdapterRig();
        var foreign = rig.CreateRegistry();
        foreign.Version.ShouldBe(rig.Registry.Version);
        using RequestBudget budget = AdapterRig.Budget(token: TestContext.Current.CancellationToken);

        await Should.ThrowAsync<ArgumentException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(foreign, rig.Key(), budget, budget.Token));

        rig.East.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
        budget.BackendCalls.ShouldBe(0);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task DotSegments_AreRefusedBeforeAnySend(string id)
    {
        await using var rig = new AdapterRig();
        var key = new ResourceKey(rig.Key().Shard, AdapterRig.Patient, ResourceId.Parse(id));
        using RequestBudget budget = AdapterRig.Budget(token: TestContext.Current.CancellationToken);

        await Should.ThrowAsync<ArgumentException>(async () =>
            await new HttpShardReadBinding(rig.Router).ReadAsync(rig.Registry, key, budget, budget.Token));

        rig.East.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
        budget.BackendCalls.ShouldBe(0);
    }

    // Move elapsed request time independently of timer delivery, as when a credential error wins a timer race.
    private sealed class RequestClock : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }
}
