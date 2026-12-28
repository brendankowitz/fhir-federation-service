using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Ignixa.Federation.Core.Diagnostics;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The only way to seal replay facts: it counts every encryption before it happens (key custody §2). It reserves blocks of
/// counts from an <see cref="IEncryptionCounter"/>, keeps them in memory per key version, and hands each request an
/// <see cref="EncryptionAllotment"/> whose counted protector seals only within it. One per process; thread-safe.
/// </summary>
/// <remarks>
/// <para>
/// <b>Before the unit, never inside it.</b> A caller takes its allotment with <see cref="TakeAsync"/> before it runs its
/// unit, while it holds nothing: <c>encryptionsPerRun × (1 + <see cref="PlacementUnitRunner.MaxRestarts"/>)</c> counts,
/// enough for every run the runner may make. The counter is touched only by a refill here, so never under F or K, and a
/// counted protector never refills.
/// </para>
/// <para>
/// <b>Refills.</b> One refill at a time per key version (single-flight); concurrent takers wait for it. A refill the counter
/// refuses (at <see cref="Limit"/>, with no provisioned counter, or because the database forces delayed durability) or
/// cannot confirm (a timeout or a lost reply) adds nothing to memory and is the payload-free
/// <see cref="PlacementUnavailableException"/>; an unconfirmed block stays counted and is never handed out. A taker whose
/// refill failed takes from memory if an allotment returned meanwhile covers it, and fails otherwise. A take the key
/// version's remaining capacity, as last seen, cannot cover in whole blocks is refused before any refill, so no capacity is
/// spent on it. So the durable count only grows, and covers every nonce.
/// </para>
/// <para>
/// <b>What a crash loses.</b> <see cref="MaxBlockSize"/> bounds one refill, not the loss: a crash loses every count this
/// process holds and has not used, the unused counts in memory and the unused remainder of every outstanding allotment.
/// A take larger than a block holds several blocks, so the loss can be several blocks. Lost counts are never reused; they
/// only bring the next rotation closer.
/// </para>
/// <para>
/// <b>Alerting.</b> <see cref="ReservedMetricName"/> gauges the reserved count of the key version this process currently
/// seals under, as last seen by it, for the rotation alert at <see cref="AlertThreshold"/>; a version no longer current is
/// not reported, so the alert clears once a new version is current. <see cref="RefusalsMetricName"/> counts refused refills
/// by <c>reason</c> (<c>limit</c>, <c>missing</c>, <c>durability</c>, <c>unavailable</c>), each reported at 0 when this
/// sealer first uses a key version, so a first refusal is an increase. The host may also log; Core does not.
/// </para>
/// <para>
/// <b>No uncounted path.</b> A store takes this type, never a raw <see cref="IReplayFactProtector"/>, and seals only through
/// an allotment's protector; <see cref="Opener"/> opens sealed facts and refuses to seal.
/// </para>
/// </remarks>
public sealed class ReplayFactSealing
{
    /// <summary>The hard limit of encryptions per key version: 2^28.</summary>
    public const long Limit = 1L << 28;

    /// <summary>The reserved count at which a key version must be rotated: 2^27.</summary>
    public const long AlertThreshold = 1L << 27;

    /// <summary>The smallest block size.</summary>
    public const int MinBlockSize = 1;

    /// <summary>The default block size.</summary>
    public const int DefaultBlockSize = 1024;

    /// <summary>The default deadline of one refill, whatever its takers wait for.</summary>
    public static readonly TimeSpan DefaultRefillTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The largest block size: the most one refill reserves. It does not bound what a crash loses, which is every unused
    /// count this process holds, in memory and in outstanding allotments (see the remarks).
    /// </summary>
    public const int MaxBlockSize = 65536;

    /// <summary>The gauge of reserved counts per key version, tagged <c>key_version</c>.</summary>
    public const string ReservedMetricName = "federation.ledger.encryption.reserved";

    /// <summary>The counter of refused refills, tagged <c>key_version</c> and <c>reason</c>.</summary>
    public const string RefusalsMetricName = "federation.ledger.encryption.refusals";

    // Every live sealer, for the reserved gauge; weak, so a sealer that is no longer used drops out of it.
    private static readonly ConditionalWeakTable<ReplayFactSealing, object?> Live = new();

    private static readonly Counter<long> Refusals = FederationTelemetry.Meter.CreateCounter<long>(
        RefusalsMetricName, "{refill}", "Refused encryption-counter refills, by key version and reason (limit, missing, durability, unavailable).");

    // Every refusal reason, each reported at 0 when a sealer first uses a key version.
    private static readonly string[] RefusalReasons = ["limit", "missing", "durability", "unavailable"];

    private readonly IReplayFactProtector _protector;
    private readonly IEncryptionCounter _counter;
    private readonly int _blockSize;
    private readonly TimeSpan _refillTimeout;
    private readonly ConcurrentDictionary<int, Pool> _pools = new();

    // The reserved count this sealer last saw for each key version it refilled.
    private readonly ConcurrentDictionary<int, long> _reserved = new();

    static ReplayFactSealing() => FederationTelemetry.Meter.CreateObservableGauge(
        ReservedMetricName,
        ObserveCurrentVersions,
        "{encryption}",
        "Replay-fact encryptions reserved under the key version this process currently seals under, as last seen by it; rotate the key version at 2^27.");

    /// <param name="protector">The raw replay fact protector; it is reachable only through allotments and <see cref="Opener"/>.</param>
    /// <param name="counter">The durable encryption counter.</param>
    /// <param name="blockSize">How many counts one refill reserves, <see cref="MinBlockSize"/> to <see cref="MaxBlockSize"/>.</param>
    /// <exception cref="ArgumentNullException">A dependency is <see langword="null"/>.</exception>
    /// <param name="refillTimeout">
    /// The deadline of one refill, <see cref="DefaultRefillTimeout"/> when omitted: past it the refill fails (503), its
    /// reservation counts as used whenever it answers and never enters memory, and a later taker starts a fresh refill.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="blockSize"/> is outside its bound, or <paramref name="refillTimeout"/> is not positive or is longer than <see cref="PlacementTimeouts.Max"/>.</exception>
    public ReplayFactSealing(IReplayFactProtector protector, IEncryptionCounter counter, int blockSize = DefaultBlockSize, TimeSpan? refillTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(counter);
        ArgumentOutOfRangeException.ThrowIfLessThan(blockSize, MinBlockSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(blockSize, MaxBlockSize);
        _refillTimeout = PlacementTimeouts.Require(refillTimeout ?? DefaultRefillTimeout, nameof(refillTimeout));
        _protector = protector;
        _counter = counter;
        _blockSize = blockSize;
        Opener = new OpenOnlyProtector(protector);
        Live.AddOrUpdate(this, null);
    }

    /// <summary>Gets a protector that opens sealed facts and refuses to seal: decrypting draws no nonce.</summary>
    public IReplayFactProtector Opener { get; }

    /// <summary>
    /// Takes one request's allotment under the current key version from memory, refilling first if short. Call it before
    /// the request's unit runs, while nothing is held, and dispose it when the request ends.
    /// </summary>
    /// <param name="encryptionsPerRun">The encryptions one body run makes; the allotment covers every run the runner may make.</param>
    /// <param name="cancellationToken">Cancels the wait; a refill already sent completes for other takers.</param>
    /// <returns>The allotment.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="encryptionsPerRun"/> is not positive.</exception>
    /// <exception cref="PlacementUnavailableException">A refill was refused, failed or is uncertain.</exception>
    public async Task<EncryptionAllotment> TakeAsync(int encryptionsPerRun, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(encryptionsPerRun, 1);
        long count = (long)encryptionsPerRun * (1 + PlacementUnitRunner.MaxRestarts);

        // A budget no key version can hold is refused before the pool or the counter is touched: refilling toward it
        // would reserve the whole version's budget and then fail anyway.
        if (count > Limit)
        {
            throw new ArgumentOutOfRangeException(nameof(encryptionsPerRun), encryptionsPerRun, "The budget exceeds a key version's encryption limit.");
        }

        int keyVersion = _protector.CurrentKeyVersion;
        Pool pool = PoolFor(keyVersion);
        while (true)
        {
            Task refill;
            lock (pool)
            {
                if (pool.Available >= count)
                {
                    pool.Available -= count;
                    return new EncryptionAllotment(this, _protector, keyVersion, count);
                }

                // Refused before any refill when the capacity last seen cannot cover the shortfall in whole blocks: the
                // counter would grant blocks up to the limit and then refuse, spending capacity on a take that fails.
                // Never while a refill is in flight: the taker joins it and re-evaluates once it has credited the pool.
                long blocks = (count - pool.Available + _blockSize - 1) / _blockSize;
                if (pool.Refill is null && _reserved.TryGetValue(keyVersion, out long seen) && seen + (blocks * _blockSize) > Limit)
                {
                    Refuse(keyVersion, "limit");
                    throw new PlacementUnavailableException();
                }

                // Single-flight: the first short taker starts the refill, the rest wait for the same one. Its fault is
                // observed here too, so a refill every taker stopped waiting for never surfaces as unobserved.
                if (pool.Refill is null)
                {
                    pool.Refill = RefillAsync(pool, keyVersion);
                    pool.Refill.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }

                refill = pool.Refill;
            }

            try
            {
                await refill.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (PlacementUnavailableException)
            {
                // The refill failed, but an allotment returned meanwhile may cover this take.
                lock (pool)
                {
                    if (pool.Available >= count)
                    {
                        pool.Available -= count;
                        return new EncryptionAllotment(this, _protector, keyVersion, count);
                    }
                }

                throw;
            }
        }
    }

    // Returns an allotment no encryption started from.
    internal void Return(int keyVersion, long count)
    {
        Pool pool = PoolFor(keyVersion);
        lock (pool)
        {
            pool.Available += count;
        }
    }

    private async Task RefillAsync(Pool pool, int keyVersion)
    {
        // Leave the caller's lock before any work.
        await Task.Yield();
        try
        {
            EncryptionReservation reservation;
            bool late;
            Task<EncryptionReservation>? reserve = null;

            // Not a taker's token: one taker's cancellation must not fail the refill the others wait on. The refill has its
            // own deadline instead, which it also gives the counter; it is disposed once the reservation has answered.
#pragma warning disable CA2000 // disposed by DisposeWhenAnswered, once the reservation has answered
            var deadline = new CancellationTokenSource(_refillTimeout);
#pragma warning restore CA2000
            try
            {
                // The deadline runs from before the call, so a counter that blocks before returning its task (breaking
                // IEncryptionCounter's contract) spends the deadline rather than restarting it.
                reserve = _counter.ReserveAsync(keyVersion, _blockSize, deadline.Token);
                reservation = await reserve.WaitAsync(deadline.Token).ConfigureAwait(false);

                // Sampled after the await resumes, not when the grant completed: a grant that completed just before the
                // deadline can still read as late if its continuation is delayed, and one that completed after it as on
                // time if the deadline's timer is delayed. Both are safe: every grant is durably counted, so crediting it
                // or refusing it (counted, nothing credited) never reuses a count.
                late = deadline.IsCancellationRequested;
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                // Uncertain or failed, a timeout included: the block may be counted, so it is used. Nothing is added, and
                // whatever a late reservation answers is observed and dropped, never credited.
                Abandon(reserve);
                Refuse(keyVersion, "unavailable");
                throw new PlacementUnavailableException();
            }
            finally
            {
                DisposeWhenAnswered(reserve, deadline);
            }

            switch (reservation.Status)
            {
                case EncryptionReservationStatus.Granted when late:
                    // A grant completed after the deadline fired (from a counter that blocked before returning its task):
                    // the block stays counted, as every grant is, and nothing is credited. The deadline is a timer, so under
                    // load it can fire later than its nominal time, and a grant completing before it fires is credited;
                    // that is safe, since every grant is durably counted. Refusing a grant once the deadline has fired
                    // bounds how long one refill can affect its takers.
                    lock (pool)
                    {
                        Observe(keyVersion, reservation.Count);
                    }

                    Refuse(keyVersion, "unavailable");
                    throw new PlacementUnavailableException();
                case EncryptionReservationStatus.Granted:
                    // The count seen and the pool move together, so no taker sees the new count without its block.
                    lock (pool)
                    {
                        Observe(keyVersion, reservation.Count);
                        pool.Available += _blockSize;
                    }

                    return;
                case EncryptionReservationStatus.LimitReached:
                    lock (pool)
                    {
                        Observe(keyVersion, reservation.Count);
                    }

                    Refuse(keyVersion, "limit");
                    throw new PlacementUnavailableException();
                case EncryptionReservationStatus.Missing:
                    Refuse(keyVersion, "missing");
                    throw new PlacementUnavailableException();
                case EncryptionReservationStatus.DurabilityForced:
                    Refuse(keyVersion, "durability");
                    throw new PlacementUnavailableException();
                default:
                    Refuse(keyVersion, "unavailable");
                    throw new PlacementUnavailableException();
            }
        }
        finally
        {
            lock (pool)
            {
                pool.Refill = null;
            }
        }
    }

    // The gauge reports, per key version, the highest count any live sealer saw for the version it currently seals under,
    // and nothing for versions no sealer seals under any more: once a new version is current, the old version's count
    // stops being reported, so a rotation alert on it clears. A sealer that has not refilled its current version yet
    // reports nothing for it.
    private static IEnumerable<Measurement<long>> ObserveCurrentVersions()
    {
        var current = new Dictionary<int, long>();
        foreach (KeyValuePair<ReplayFactSealing, object?> live in Live)
        {
            int keyVersion = live.Key._protector.CurrentKeyVersion;
            if (live.Key._reserved.TryGetValue(keyVersion, out long reserved))
            {
                current[keyVersion] = Math.Max(current.GetValueOrDefault(keyVersion), reserved);
            }
        }

        return current.Select(pair => new Measurement<long>(pair.Value, new KeyValuePair<string, object?>("key_version", pair.Key)));
    }

    // The key version's pool; the first use reports every refusal reason at 0 for it (#131).
    private Pool PoolFor(int keyVersion) => _pools.GetOrAdd(keyVersion, version =>
    {
        foreach (string reason in RefusalReasons)
        {
            Refusals.Add(0, new KeyValuePair<string, object?>("key_version", version), new KeyValuePair<string, object?>("reason", reason));
        }

        return new Pool();
    });

    // A reservation the refill gave up on: its outcome, whenever it comes, is observed and dropped.
    private static void Abandon(Task<EncryptionReservation>? reserve) =>
        reserve?.ContinueWith(static answered => _ = answered.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static void DisposeWhenAnswered(Task<EncryptionReservation>? reserve, CancellationTokenSource deadline)
    {
        if (reserve is null || reserve.IsCompleted)
        {
            deadline.Dispose();
            return;
        }

        reserve.ContinueWith(static (_, source) => ((CancellationTokenSource)source!).Dispose(), deadline, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Observe(int keyVersion, long reserved) =>
        _reserved.AddOrUpdate(keyVersion, reserved, (_, seen) => Math.Max(seen, reserved));

    private static void Refuse(int keyVersion, string reason) =>
        Refusals.Add(1, new KeyValuePair<string, object?>("key_version", keyVersion), new KeyValuePair<string, object?>("reason", reason));

    private sealed class Pool
    {
        public long Available { get; set; }

        public Task? Refill { get; set; }
    }

    private sealed class OpenOnlyProtector(IReplayFactProtector inner) : IReplayFactProtector
    {
        public int CurrentKeyVersion => inner.CurrentKeyVersion;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) =>
            throw new InvalidOperationException("Replay facts are sealed only through an encryption allotment (ReplayFactSealing.TakeAsync).");

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) =>
            inner.Open(keyVersion, sealedFacts, associatedData);
    }
}
