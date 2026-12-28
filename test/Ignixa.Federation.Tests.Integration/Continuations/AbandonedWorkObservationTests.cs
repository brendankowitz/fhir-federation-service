using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Ignixa.Federation.Api.Continuations;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// The key ring's observation of work it may abandon: once such a task has faulted and been collected, its fault never
/// surfaces as an unobserved task exception. Collection is proven, not assumed.
/// </summary>
public sealed class AbandonedWorkObservationTests
{
    // Both tasks are faulted unobserved and dropped holding only a weak reference. The control, not passed through the helper,
    // proves the detector: its fault must surface once it is collected. The observed one's must not.
    [Fact]
    public async Task AFaultedTaskPassedThroughTheHelper_IsCollected_WithoutAnUnobservedFault()
    {
        string run = Guid.NewGuid().ToString("N");
        string observedFault = $"The observed task failed ({run}).";
        string controlFault = $"The control task failed ({run}).";
        var surfaced = new ConcurrentQueue<string>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            foreach (Exception fault in e.Exception.InnerExceptions.Where(f => f.Message.Contains(run, StringComparison.Ordinal)))
            {
                surfaced.Enqueue(fault.Message);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            WeakReference observed = DropFaulted(observedFault, observe: true);
            WeakReference control = DropFaulted(controlFault, observe: false);

            // A task's exception holder is finalized after the collection that frees the task; waiting for finalizers after
            // the weak references die runs it.
            for (int round = 0; round < 100 && (observed.IsAlive || control.IsAlive); round++)
            {
                await Task.Yield();
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            observed.IsAlive.ShouldBeFalse("the observed task was never collected");
            control.IsAlive.ShouldBeFalse("the control task was never collected");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        surfaced.ShouldContain(controlFault, "the detector missed an unobserved fault");
        surfaced.ShouldNotContain(observedFault);
    }

    // Faults a task without reading its exception, confirms it faulted, optionally passes it through the helper, and drops
    // it. Not inlined, so no reference survives in the caller's frame.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DropFaulted(string message, bool observe)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetException(new InvalidOperationException(message));
        Task task = source.Task;
        task.IsFaulted.ShouldBeTrue();
        if (observe)
        {
            ContinuationKeyRing.ObserveIfAbandoned(task);
        }

        return new WeakReference(task);
    }
}
