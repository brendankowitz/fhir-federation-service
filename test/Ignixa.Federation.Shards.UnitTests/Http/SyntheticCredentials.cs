using System.Collections.Concurrent;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;

namespace Ignixa.Federation.Shards.UnitTests.Http;

/// <summary>
/// Hands out a fixed synthetic token and records every acquisition, so tests can prove when a credential was not used,
/// which identity was asked for, and that a backend only ever saw a token this provider issued.
/// </summary>
internal sealed class SyntheticCredentials : IShardCredentialProvider
{
    public const string Token = "synthetic-token";

    private readonly ConcurrentQueue<ShardAuth> _requested = new();
    private readonly ConcurrentQueue<string> _issued = new();
    private int _calls;

    /// <summary>Gets or sets what the next acquisitions return or do; by default they return <see cref="Token"/>.</summary>
    public Func<CancellationToken, ValueTask<string>> Acquire { get; set; } = _ => ValueTask.FromResult(Token);

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Gets every identity asked for, in order.</summary>
    public IReadOnlyList<ShardAuth> Requested => [.. _requested];

    /// <summary>Gets every token handed out, in order of completion.</summary>
    public IReadOnlyList<string> Issued => [.. _issued];

    public ValueTask<string> GetAccessTokenAsync(ShardAuth auth, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        _requested.Enqueue(auth);

        // A synchronous throw from Acquire still escapes synchronously, as before; only a token is recorded.
        ValueTask<string> token = Acquire(cancellationToken);
        if (!token.IsCompletedSuccessfully)
        {
            return RecordAsync(token);
        }

        string value = token.Result;
        _issued.Enqueue(value);
        return ValueTask.FromResult(value);
    }

    private async ValueTask<string> RecordAsync(ValueTask<string> pending)
    {
        string value = await pending.ConfigureAwait(false);
        _issued.Enqueue(value);
        return value;
    }
}
