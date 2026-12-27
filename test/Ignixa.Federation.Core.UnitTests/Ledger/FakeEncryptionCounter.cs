using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.UnitTests.Ledger;

/// <summary>
/// An in-memory encryption counter with the SQL counter's semantics: one row per provisioned key version, reserve only up
/// to the limit, never decrease. It can hold refills at a gate, lose a reply after counting, or have no row.
/// </summary>
internal sealed class FakeEncryptionCounter : IEncryptionCounter
{
    private readonly object _gate = new();
    private readonly Dictionary<int, long> _reserved = [];
    private int _calls;
    private bool _loseNextReply;
    private bool _durabilityForced;

    /// <summary>Gets or sets a gate every reserve waits on before it counts, to hold refills in flight.</summary>
    public TaskCompletionSource? Hold { get; set; }

    /// <summary>Gets the number of reserve calls.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Provisions a key version's row at <paramref name="reserved"/>.</summary>
    public void Provision(int keyVersion, long reserved = 0)
    {
        lock (_gate)
        {
            _reserved[keyVersion] = reserved;
        }
    }

    /// <summary>Gets a key version's reserved count.</summary>
    public long Reserved(int keyVersion)
    {
        lock (_gate)
        {
            return _reserved[keyVersion];
        }
    }

    /// <summary>Every reserve refuses, counting nothing, as a database with <c>DELAYED_DURABILITY = FORCED</c> does.</summary>
    public void ForceDelayedDurability()
    {
        lock (_gate)
        {
            _durabilityForced = true;
        }
    }

    /// <summary>The next reserve counts, then reports failure: an uncertain outcome.</summary>
    public void LoseNextReply()
    {
        lock (_gate)
        {
            _loseNextReply = true;
        }
    }

    public async Task<EncryptionReservation> ReserveAsync(int keyVersion, int count, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        if (Hold is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        lock (_gate)
        {
            if (_durabilityForced)
            {
                return EncryptionReservation.DurabilityForced;
            }

            if (!_reserved.TryGetValue(keyVersion, out long reserved))
            {
                return EncryptionReservation.Missing;
            }

            if (reserved + count > ReplayFactSealing.Limit)
            {
                return EncryptionReservation.LimitReached(reserved);
            }

            _reserved[keyVersion] = reserved + count;
            if (_loseNextReply)
            {
                _loseNextReply = false;
                throw new PlacementUnavailableException();
            }

            return EncryptionReservation.Granted(reserved + count);
        }
    }
}
