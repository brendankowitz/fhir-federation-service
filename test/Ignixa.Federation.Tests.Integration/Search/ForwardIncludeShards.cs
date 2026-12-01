using System.Text;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// A scripted shard client for forward includes: it answers an <c>_id</c> search with the stored resources of the searched
/// type whose id was requested, in store order, on one terminal page, and records every search it was asked. A request
/// whose <c>_count</c> is smaller than the rows it matches fails the test, because the double has no next link to offer.
/// </summary>
internal sealed class ForwardIncludeShards : IShardClient
{
    private readonly List<ShardEntry> _store = [];
    private readonly List<string> _calls = [];

    /// <summary>Gets or sets an error every call throws, as a failing transport would.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Gets each search as <c>shard Type?_id=ids</c>, in start order.</summary>
    public IReadOnlyList<string> Calls => _calls;

    /// <summary>Adds a stored resource and returns it.</summary>
    public ShardEntry Add(string shard, string type, string id, string? version = "1")
    {
        var entry = new ShardEntry(
            new ResourceKey(ShardId.Parse(shard), ResourceType.Parse(type), ResourceId.Parse(id)),
            version,
            null,
            Encoding.UTF8.GetBytes($$"""{"resourceType":"{{type}}","id":"{{id}}","note":"{{shard}}"}"""));
        _store.Add(entry);
        return entry;
    }

    /// <inheritdoc/>
    public Task<ShardPage> SearchAsync(ShardSearchRequest request, CancellationToken cancellationToken)
    {
        string ids = request.Parameters.Single(p => p.Key == "_id").Value;
        _calls.Add($"{request.Shard} {request.Type.Value}?_id={ids}");
        if (Failure is not null)
        {
            throw Failure;
        }

        HashSet<string> wanted = [.. ids.Split(',')];
        ShardEntry[] found =
        [
            .. _store.Where(e => e.Key.Shard == request.Shard && e.Key.Type == request.Type && wanted.Contains(e.Key.Id.Value)),
        ];
        if (found.Length > request.PageSize)
        {
            throw new InvalidOperationException($"The request asked for {request.PageSize} rows but {found.Length} are stored; this double cannot page.");
        }

        return Task.FromResult(new ShardPage(found, null, null));
    }

    /// <inheritdoc/>
    public Task<ShardPage> ContinueAsync(ShardCursor cursor, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The scripted shards never issue a next link.");
}
