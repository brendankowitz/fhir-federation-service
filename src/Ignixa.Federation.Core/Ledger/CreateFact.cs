using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The <c>CreatePair</c> placement (tag 1) of a claim's protected facts (#164): the sentinel frozen for entry
/// <paramref name="Entry"/> and the placement key its target is reserved under. With the entry's own identity and pinned
/// target, it is everything the create's reserved pair is rebuilt from.
/// </summary>
/// <remarks>
/// The placement key can name a patient's resource, so it is held only inside the sealed claim facts; both the sentinel
/// and the key print redacted.
/// </remarks>
/// <param name="Entry">The request entry, 0 to <see cref="ClaimFacts.MaxEntries"/> - 1.</param>
/// <param name="Sentinel">The sentinel frozen for the entry (<see cref="AdmissionBinding.Sentinels"/>).</param>
/// <param name="Key">The placement key the entry's target and its sentinel are reserved under.</param>
public sealed record CreateFact(int Entry, SentinelId Sentinel, PlacementKey Key)
{
    /// <summary>Gets the request entry.</summary>
    public int Entry { get; } = ClaimFacts.Entry(Entry, nameof(Entry));

    /// <summary>Gets the sentinel frozen for the entry.</summary>
    public SentinelId Sentinel { get; } = Sentinel ?? throw new ArgumentNullException(nameof(Sentinel));

    /// <summary>Gets the placement key the entry's target is reserved under.</summary>
    public PlacementKey Key { get; } = Key ?? throw new ArgumentNullException(nameof(Key));
}
