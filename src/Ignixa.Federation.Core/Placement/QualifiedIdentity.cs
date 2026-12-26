using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Core.Placement;

/// <summary>
/// An exact resource identity on one shard. <c>Patient/A1</c> on two shards is two identities.
/// </summary>
/// <param name="ShardAlias">The shard that holds, or will hold, the resource.</param>
/// <param name="Type">The resource type.</param>
/// <param name="Id">The logical id on that shard.</param>
public sealed record QualifiedIdentity(ShardAlias ShardAlias, ResourceType Type, ResourceId Id)
{
    /// <summary>Gets the shard that holds, or will hold, the resource.</summary>
    public ShardAlias ShardAlias { get; } = ShardAlias ?? throw new ArgumentNullException(nameof(ShardAlias));

    /// <summary>Gets the resource type.</summary>
    public ResourceType Type { get; } = Type ?? throw new ArgumentNullException(nameof(Type));

    /// <summary>Gets the logical id on that shard.</summary>
    public ResourceId Id { get; } = Id ?? throw new ArgumentNullException(nameof(Id));

    /// <summary>Returns a redacted description that reveals the shard and type but not the id.</summary>
    /// <returns>A redacted description.</returns>
    /// <remarks>The id can name a patient's resource, and this record is nested in logged placement records.</remarks>
    public override string ToString() => $"QualifiedIdentity {{ ShardAlias = {ShardAlias}, Type = {Type}, Id = <redacted> }}";
}
