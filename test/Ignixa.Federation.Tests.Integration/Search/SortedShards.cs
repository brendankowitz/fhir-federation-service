using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// A synthetic transport for the two-shard world whose <c>Patient</c> rows carry <c>meta.lastUpdated</c>. A search that
/// asks for <c>_sort=_lastUpdated</c> or <c>_sort=-_lastUpdated</c> is answered in that order (equal instants by id), any
/// other search in row order, <c>_count</c> at a time with opaque <c>FollowGet</c> cursors that replay deterministically
/// while the rows are unchanged. Like a real transport it charges the request budget and records what it was asked.
/// </summary>
/// <remarks>
/// The standard rows put equal instants on both shards and on one shard, and give both shards a <c>Patient/dup</c> at
/// the same instant, so only shard identity tells the two apart.
/// </remarks>
internal sealed class SortedShards : IShardClientFactory
{
    public static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly string[] ShardNames = ["east", "west"];

    private readonly ConcurrentQueue<ShardCall> _calls = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Row>> _rows;
    private int _clients;

    public SortedShards()
    {
        _rows = new Dictionary<string, List<Row>>(StringComparer.Ordinal)
        {
            ["east"] = [new("a", 1), new("dup", 2), new("c", 3), new("e", 3), new("g", 5)],
            ["west"] = [new("b", 1), new("dup", 2), new("d", 3), new("f", 4), new("h", 5)],
        };
    }

    /// <summary>Gets every call that reached the transport, in arrival order.</summary>
    public IReadOnlyList<ShardCall> Calls => [.. _calls];

    /// <summary>Gets how many clients the route created, which is zero when it refused before any owner I/O could start.</summary>
    public int ClientsCreated => Volatile.Read(ref _clients);

    /// <summary>Gets or sets the shard whose calls fail with a transport error.</summary>
    public string? FailingShard { get; set; }

    /// <summary>Extra opaque query text to exercise replay cursor size limits.</summary>
    public string CursorSuffix { get; set; } = string.Empty;

    /// <summary>The owner whose otherwise usable entries carry an invalid resource representation.</summary>
    public string? UnservableShard { get; set; }

    /// <summary>Gets or sets an unrelated internal error <see cref="CreateClient"/> throws instead of creating a client.</summary>
    public Func<Exception>? CreateFault { get; set; }

    /// <summary>Gets the full URLs of every row in the federation's global order for <paramref name="direction"/>.</summary>
    /// <remarks>Instant in the direction, then registry ordinal (east before west), then each shard's own tie order.</remarks>
    public IReadOnlyList<string> GlobalOrder(LastUpdatedSort direction)
    {
        lock (_gate)
        {
            (string Url, DateTimeOffset At)[] rows =
            [
                .. ShardNames.SelectMany(shard => Sorted(shard, direction).Select(r => (Url(shard, r.Id), r.LastUpdated))),
            ];
            return [.. (direction == LastUpdatedSort.Ascending ? rows.OrderBy(r => r.At) : rows.OrderByDescending(r => r.At)).Select(r => r.Url)];
        }
    }

    /// <summary>Gets the exact raw JSON the shard serves for a row.</summary>
    public string Json(string shard, string id)
    {
        lock (_gate)
        {
            return Encoding.UTF8.GetString(Serialize(shard, _rows[shard].Single(r => r.Id == id)));
        }
    }

    /// <summary>Gets the full URL a row is served under.</summary>
    public static string Url(string shard, string id) => $"https://fhir-{shard}.example.org/Patient/{id}";

    /// <summary>Updates a row in place, so it moves to <paramref name="second"/> seconds after <see cref="Epoch"/>.</summary>
    public void Touch(string shard, string id, int second)
    {
        lock (_gate)
        {
            List<Row> rows = _rows[shard];
            int at = rows.FindIndex(r => r.Id == id);
            rows[at] = new Row(id, second);
        }
    }

    /// <summary>Finds the shard and id of a served full URL.</summary>
    public static (string Shard, string Id) Parse(string fullUrl)
    {
        var uri = new Uri(fullUrl);
        return (uri.Host["fhir-".Length..uri.Host.IndexOf('.', StringComparison.Ordinal)], uri.Segments[^1]);
    }

    public bool FitsSearchRequest(ShardSearchRequest request) => true;

    public IShardClient CreateClient(SearchCapabilities view, RequestBudget budget)
    {
        Interlocked.Increment(ref _clients);
        if (CreateFault?.Invoke() is { } fault)
        {
            throw fault;
        }

        return new Client(this, view.Registry, budget);
    }

    private IEnumerable<Row> Sorted(string shard, LastUpdatedSort? direction) =>
        direction switch
        {
            LastUpdatedSort.Ascending => _rows[shard].OrderBy(r => r.LastUpdated).ThenBy(r => r.Id, StringComparer.Ordinal),
            LastUpdatedSort.Descending => _rows[shard].OrderByDescending(r => r.LastUpdated).ThenBy(r => r.Id, StringComparer.Ordinal),
            _ => _rows[shard],
        };

    private static byte[] Serialize(string shard, Row row) => Encoding.UTF8.GetBytes(
        "{\"resourceType\":\"Patient\",\"id\":\"" + row.Id + "\",\"meta\":{\"lastUpdated\":\""
        + row.LastUpdated.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        + "\"},\"name\":[{\"family\":\"" + shard + "\"}]}");

    private static LastUpdatedSort? Direction(string? sort) => sort switch
    {
        "_lastUpdated" => LastUpdatedSort.Ascending,
        "-_lastUpdated" => LastUpdatedSort.Descending,
        _ => null,
    };

    private sealed record Row(string Id, DateTimeOffset LastUpdated)
    {
        public Row(string id, int second)
            : this(id, Epoch.AddSeconds(second))
        {
        }
    }

    private sealed class Client(SortedShards script, ShardRegistry registry, RequestBudget budget) : IShardClient
    {
        public Task<ShardPage> SearchAsync(ShardSearchRequest request, CancellationToken cancellationToken)
        {
            script._calls.Enqueue(new ShardCall(
                request.Shard.Value,
                request.Method,
                string.Join('&', request.Parameters.Select(p => $"{p.Key}={p.Value}")),
                request.PageSize,
                Target: null));
            Send(request.Shard, cancellationToken);
            string? sort = request.Parameters.FirstOrDefault(p => p.Key == "_sort")?.Value;
            return Task.FromResult(Answer(request.Shard, request.Type, sort, 0, request.PageSize,
                target => ShardCursor.Next(request, Profile(request.Shard), target)));
        }

        public Task<ShardPage> ContinueAsync(ShardCursor cursor, CancellationToken cancellationToken)
        {
            script._calls.Enqueue(new ShardCall(cursor.Shard.Value, Method: null, Parameters: null, PageSize: 0, cursor.Target));
            Send(cursor.Shard, cancellationToken);
            Dictionary<string, string> query = new Uri(cursor.Target).Query.TrimStart('?').Split('&')
                .Select(p => p.Split('=', 2))
                .ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            return Task.FromResult(Answer(cursor.Shard, cursor.Type, query.GetValueOrDefault("_sort"),
                int.Parse(query["_offset"], CultureInfo.InvariantCulture), int.Parse(query["_count"], CultureInfo.InvariantCulture),
                target => new ShardCursor(cursor.Shard, cursor.Type, target, cursor.Redemption)));
        }

        private BackendProfile Profile(ShardId id) =>
            registry.TryGetById(id, out ShardDescriptor? shard) ? shard.Profile : throw new InvalidOperationException("Unknown shard.");

        private void Send(ShardId shard, CancellationToken cancellationToken)
        {
            budget.BeforeBackendCall();
            cancellationToken.ThrowIfCancellationRequested();
            if (shard.Value == script.FailingShard)
            {
                throw new HttpRequestException("synthetic transport failure at https://fhir-west.example.org/secret-path");
            }
        }

        private ShardPage Answer(ShardId shard, ResourceType type, string? sort, int offset, int count, Func<string, ShardCursor> cursor)
        {
            Row[] all;
            lock (script._gate)
            {
                all = type.Value == "Patient" ? [.. script.Sorted(shard.Value, Direction(sort))] : [];
            }

            var entries = new List<ShardEntry>();
            foreach (Row row in all.Skip(offset).Take(count))
            {
                byte[] json = shard.Value == script.UnservableShard ? "[]"u8.ToArray() : Serialize(shard.Value, row);
                budget.OnResponseBytesConsumed(json.Length);
                entries.Add(new ShardEntry(new ResourceKey(shard, type, ResourceId.Parse(row.Id)), null, row.LastUpdated, json));
            }

            int end = offset + count;
            ShardCursor? next = end < all.Length
                ? cursor($"https://fhir-{shard.Value}.example.org/{type.Value}?_getpages=sorted-{shard.Value}&_offset={end}&_count={count}"
                    + (sort is null ? string.Empty : $"&_sort={sort}") + script.CursorSuffix)
                : null;
            return new ShardPage(entries, next, null);
        }
    }
}
