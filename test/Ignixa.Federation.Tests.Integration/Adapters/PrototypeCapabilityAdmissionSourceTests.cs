using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Shards.UnitTests.Http;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Adapters;

public sealed class PrototypeCapabilityAdmissionSourceTests
{
    [Fact]
    public async Task Admission_UsesRealProbes_AndWithdrawsOnIdenticalEvidenceReplacement()
    {
        await using var rig = new AdapterRig();
        await rig.StartAsync();
        var source = new PrototypeCapabilityAdmissionSource(rig.Router, rig.Refresher);

        CapabilityAdmission admission = (await source.TryAdmitAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();

        admission.Capabilities.Registry.ShouldBeSameAs(rig.Registry);
        admission.ReadableResourceTypes.ShouldBe([AdapterRig.Patient]);
        admission.Capabilities.Resources.Select(r => r.Type).ShouldBe([AdapterRig.Patient]);
        rig.East.Requests.Count.ShouldBe(6); // one metadata, control, challenge, start, two replays
        rig.West.Requests.Count.ShouldBe(6);
        admission.IsCurrent().ShouldBeTrue();
        int installed = 0;
        admission.TryCommitIfCurrent(() => installed++).ShouldBeTrue();
        installed.ShouldBe(1);
        rig.East.Requests.Count.ShouldBe(6); // currency and commit never probe

        await rig.RefreshAsync();
        admission.IsCurrent().ShouldBeFalse();
        admission.TryCommitIfCurrent(() => installed++).ShouldBeFalse();
        installed.ShouldBe(1);
        (await source.TryAdmitAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull().IsCurrent().ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneOwnerWithoutPatientName_IsNotAnAdmission_AndNoProbeIsSent(bool onWest)
    {
        await using var rig = new AdapterRig();
        LoopbackFhirServer lacking = onWest ? rig.West : rig.East;
        string metadata = PrototypeOwners.Metadata(onWest ? "west" : "east");
        string without = metadata.Replace("\"name\": \"name\"", "\"name\": \"name-x\"", StringComparison.Ordinal);
        without.ShouldNotBe(metadata, "the fixture advertises Patient name");
        rig.Override = (server, request) => ReferenceEquals(server, lacking) && request.Target == "/fhir/metadata"
            ? ScriptedResponse.Json(without) : null;
        await rig.StartAsync();
        var source = new PrototypeCapabilityAdmissionSource(rig.Router, rig.Refresher);

        (await source.TryAdmitAsync(TestContext.Current.CancellationToken)).ShouldBeNull();

        rig.East.Requests.Select(r => r.Target).ShouldBe(["/fhir/metadata"]);
        rig.West.Requests.Select(r => r.Target).ShouldBe(["/fhir/metadata"]);
    }

    [Fact]
    public async Task RefusedProbe_IsNotAnAdmission()
    {
        await using var rig = new AdapterRig();
        await rig.StartAsync();
        rig.Override = (_, request) => request.Target.Contains("ignixa-strict-probe", StringComparison.Ordinal)
            ? ScriptedResponse.Status(401) : null;
        var source = new PrototypeCapabilityAdmissionSource(rig.Router, rig.Refresher);

        (await source.TryAdmitAsync(TestContext.Current.CancellationToken)).ShouldBeNull();
        rig.West.Requests.Count.ShouldBe(1); // refused before any west probe
        rig.East.Requests.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Cancellation_AndUnexpectedCredentialFailure_AreNotRefusals()
    {
        await using var rig = new AdapterRig();
        await rig.StartAsync();
        var source = new PrototypeCapabilityAdmissionSource(rig.Router, rig.Refresher);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var stop = await Should.ThrowAsync<OperationCanceledException>(async () => await source.TryAdmitAsync(cancelled.Token));
        stop.CancellationToken.ShouldBe(cancelled.Token);
        var bug = new InvalidOperationException("synthetic credential provider bug");
        rig.Credentials.Acquire = _ => throw bug;
        (await Should.ThrowAsync<InvalidOperationException>(
            async () => await source.TryAdmitAsync(TestContext.Current.CancellationToken))).ShouldBeSameAs(bug);
        rig.East.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task FailedRefresh_KeepsTheOriginalAdmissionCurrent()
    {
        await using var rig = new AdapterRig();
        await rig.StartAsync();
        var source = new PrototypeCapabilityAdmissionSource(rig.Router, rig.Refresher);
        CapabilityAdmission admission = (await source.TryAdmitAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        rig.Override = (_, request) => request.Target == "/fhir/metadata" ? ScriptedResponse.Status(503) : null;

        await rig.RefreshAsync();

        admission.IsCurrent().ShouldBeTrue();
        int installed = 0;
        admission.TryCommitIfCurrent(() => installed++).ShouldBeTrue();
        installed.ShouldBe(1);
    }

    [Fact]
    public async Task Commit_HoldsPublicationUntilTheInstallFinishes()
    {
        await using var rig = new AdapterRig();
        await rig.StartAsync();
        CapabilityAdmission admission = (await new PrototypeCapabilityAdmissionSource(rig.Router, rig.Refresher)
            .TryAdmitAsync(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        var before = rig.Refresher.Current;
        var fetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.AfterFetch = (shard, _) =>
        {
            if (shard.Id == rig.Key().Shard)
            {
                fetched.TrySetResult();
            }
            else
            {
                // Refresh is serial, so west's fetch only completes after east's evidence was published.
                published.TrySetResult();
            }

            return Task.CompletedTask;
        };
        Task<bool> commit = Task.Run(() => admission.TryCommitIfCurrent(() =>
        {
            entered.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).ShouldBeTrue();
        }), TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            rig.Clock.Advance(TimeSpan.FromMinutes(10));
            await fetched.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            // A bounded negative observation after the real fetch, not a sleep used to order the race.
            Task winner = await Task.WhenAny(published.Task, Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken));
            winner.ShouldNotBeSameAs(published.Task);
            rig.Refresher.Current.ShouldBeSameAs(before);
            admission.IsCurrent().ShouldBeTrue();
        }
        finally
        {
            release.TrySetResult();
            await commit.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        (await commit).ShouldBeTrue();
        await published.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        admission.IsCurrent().ShouldBeFalse();
        admission.TryCommitIfCurrent(() => throw new InvalidOperationException("stale install")).ShouldBeFalse();
    }

    [Fact]
    public async Task ReplacementDuringProbes_RefusesTheOldEvidence()
    {
        await using var rig = new AdapterRig();
        await rig.StartAsync();
        int challenges = 0;
        rig.Override = (_, request) => request.Target.Contains("ignixa-strict-probe", StringComparison.Ordinal)
            && Interlocked.Increment(ref challenges) == 1
                ? ScriptedResponse.Status(400, beforeHead: _ => rig.RefreshAsync())
                : null;

        (await new PrototypeCapabilityAdmissionSource(rig.Router, rig.Refresher)
            .TryAdmitAsync(TestContext.Current.CancellationToken)).ShouldBeNull();

        challenges.ShouldBe(1);
        rig.West.Requests.Count.ShouldBe(2); // initial metadata and refetch, no west probes
    }

    [Fact]
    public async Task MissingEvidence_RefusesWithoutProbes()
    {
        await using var rig = new AdapterRig();

        (await new PrototypeCapabilityAdmissionSource(rig.Router, rig.Refresher)
            .TryAdmitAsync(TestContext.Current.CancellationToken)).ShouldBeNull();

        rig.East.Requests.ShouldBeEmpty();
        rig.West.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
    }
}
