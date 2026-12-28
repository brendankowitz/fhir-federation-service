using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The SQL unit opener refuses to start without an evidence writer: every effective change must reach durable evidence
/// before COMMIT, so a store that cannot write evidence must never open a unit.
/// </summary>
public sealed class SqlPlacementUnitsStartupTests
{
    private const string ConnectionString = "Server=127.0.0.1,1;Database=placement;User ID=runtime;Password=unused;";
    private static readonly HmacPlacementKeyProtector Keys = new(new byte[32], "federation-key-1");

    [Fact]
    public void WithoutAnEvidenceWriter_TheStoreRefusesToStart()
    {
        InvalidOperationException refused = Should.Throw<InvalidOperationException>(() =>
            new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), Keys, TimeSpan.FromSeconds(5), writer: null));

        refused.Message.ShouldBe(SqlPlacementUnits.NoEvidenceWriter);
    }

    [Fact]
    public void WithAnEvidenceWriter_TheStoreStarts()
    {
        Should.NotThrow(() =>
            new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), Keys, TimeSpan.FromSeconds(5), new NoWriter()));
    }

    [Theory]
    [InlineData(1L, 1)] // one tick: below a millisecond, never zero (zero means "fail at once")
    [InlineData(5_000L, 1)] // half a millisecond
    [InlineData(10_000L, 1)] // exactly one millisecond
    [InlineData(15_000L, 2)] // a millisecond and a half rounds up
    [InlineData(600_000_000L, 60_000)] // a minute
    [InlineData(6_000_000_000L, 600_000)] // the ten-minute ceiling
    public void TheLockTimeout_IsWholeMilliseconds_RoundedUp(long ticks, int milliseconds)
    {
        new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), Keys, TimeSpan.FromTicks(ticks), new NoWriter())
            .LockTimeoutMilliseconds.ShouldBe(milliseconds);
    }

    [Fact]
    public async Task AnEvidenceCallThatNeverFinishes_IsAbandonedAtTheBound_As503()
    {
        var units = new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), Keys, TimeSpan.FromSeconds(5), new NoWriter(), TimeSpan.FromMilliseconds(200));
        var never = new TaskCompletionSource<int>();

        // The call ignores its token, as a hung store would: the bound still returns.
        await Should.ThrowAsync<PlacementUnavailableException>(() => units.BoundedAsync(_ => never.Task, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheCallersCancellation_OfABoundedEvidenceCall_Propagates()
    {
        var units = new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), Keys, TimeSpan.FromSeconds(5), new NoWriter(), TimeSpan.FromMinutes(1));
        using var caller = new CancellationTokenSource();
        Task<int> call = units.BoundedAsync(_ => new TaskCompletionSource<int>().Task, caller.Token);

        await caller.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => call);
    }

    // A3.3c-1: a call abandoned at the bound that faults afterwards is still observed, so its fault never surfaces as an
    // UnobservedTaskException once the task is collected (as for the ledger's bounded read).
    [Fact]
    public async Task AnEvidenceCallThatFaultsAfterTheBound_LeavesNoUnobservedException()
    {
        string marker = Guid.NewGuid().ToString("N");
        int unobserved = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(inner => inner.Message == marker))
            {
                Interlocked.Increment(ref unobserved);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await AbandonALateFaultingCallAsync(marker);

            // The abandoned call's continuations can resume this method inline, under the helper's frame; yield first, so
            // nothing on the stack keeps the faulted call alive for the collection.
            await Task.Yield();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        unobserved.ShouldBe(0);
    }

    // In its own method, so nothing on the test's stack keeps the abandoned call alive for the collection above.
    private static async Task AbandonALateFaultingCallAsync(string marker)
    {
        var units = new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), Keys, TimeSpan.FromSeconds(5), new NoWriter(), TimeSpan.FromMilliseconds(50));
        var late = new TaskCompletionSource<int>();
        await Should.ThrowAsync<PlacementUnavailableException>(() => units.BoundedAsync(_ => late.Task, TestContext.Current.CancellationToken));
        late.SetException(new InvalidOperationException(marker));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(6_000_000_001L)]
    public void AnEvidenceTimeoutThatIsNotPositiveOrOverTenMinutes_IsRefused(long ticks)
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), Keys, TimeSpan.FromSeconds(5), new NoWriter(), TimeSpan.FromTicks(ticks)));
    }

    // Only construction is under test; nothing is ever appended.
    private sealed class NoWriter : IEvidenceWriter
    {
        public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
