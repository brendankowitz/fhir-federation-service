using Ignixa.Federation.Shards.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// A rig owns what it starts until its start returns it: a start that fails or is cancelled disposes the rig (its refresh loop
/// stopped, its servers closed) before it throws, promptly rather than at the end of a watchdog bound.
/// </summary>
public sealed class RigStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A bound well short of the rigs' 30 s watchdog: a start that only fails at the watchdog misses it.
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task APrototypeRigWhoseRefreshLoopFails_FailsFast_AndIsDisposed()
    {
        PrototypeRig? started = null;

        Exception failed = await Should.ThrowAsync<Exception>(() => PrototypeRig.StartAsync(rig => started = rig, CancellationToken.None, _ => Broken)
            .WaitAsync(Prompt, Ct));

        failed.ShouldNotBeOfType<TimeoutException>();
        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ACancelledPrototypeRigStart_IsDisposed()
    {
        PrototypeRig? started = null;
        using var cancel = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => PrototypeRig.StartAsync(
                rig =>
                {
                    started = rig;
                    cancel.Cancel();
                },
                cancel.Token)
            .WaitAsync(Prompt, Ct));

        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task AnAdmissionRigWhoseRefreshLoopFails_FailsFast_AndIsDisposed()
    {
        AdmissionRig? started = null;

        Exception failed = await Should.ThrowAsync<Exception>(() => AdmissionRig.StartAsync(rig => started = rig, CancellationToken.None, _ => Broken)
            .WaitAsync(Prompt, Ct));

        failed.ShouldNotBeOfType<TimeoutException>();
        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ACancelledAdmissionRigStart_IsDisposed()
    {
        AdmissionRig? started = null;
        using var cancel = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => AdmissionRig.StartAsync(
                rig =>
                {
                    started = rig;
                    cancel.Cancel();
                },
                cancel.Token)
            .WaitAsync(Prompt, Ct));

        started.ShouldNotBeNull().IsDisposed.ShouldBeTrue();
        started.Run.ShouldNotBeNull().IsCompleted.ShouldBeTrue();
    }

    // A fetch with a programming error, which the refresher rethrows: its loop ends, faulted, before anything is published.
    private static ShardCapabilityFetch Broken => (_, _) => throw new InvalidOperationException("a broken fetch");
}
