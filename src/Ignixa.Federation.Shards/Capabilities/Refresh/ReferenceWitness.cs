using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>The complete witness set on <see cref="Owner"/> around the Patient id <see cref="Id"/> that <see cref="Other"/> also holds.</summary>
/// <param name="Owner">The owner whose inventory holds the witnesses.</param>
/// <param name="Other">The other owner of the pair.</param>
/// <param name="Id">The shared Patient id.</param>
/// <param name="Relative">The Observation storing the relative spelling.</param>
/// <param name="Foreign">The Observation storing the other owner's absolute spelling, whose id no other inventoried Observation shares.</param>
/// <param name="CodeA">The first code of a pair whose OR proves both arms.</param>
/// <param name="CodeB">The second code of that pair.</param>
/// <param name="OtherPatient">A further Patient on the owner.</param>
/// <param name="Name">The shared Patient's family name on the owner.</param>
internal sealed record ReferenceWitness(
    ShardDescriptor Owner,
    ShardDescriptor Other,
    ResourceId Id,
    ReferenceRow Relative,
    ReferenceRow Foreign,
    string CodeA,
    string CodeB,
    ResourceId OtherPatient,
    string Name);

/// <summary>Every required pair's witnesses in both directions, each source's reference lists, and each owner's partner for diagnostics.</summary>
/// <param name="Pairs">One entry per pair of owners, in registry order; never empty.</param>
/// <param name="Partners">Each owner's first witness partner.</param>
/// <param name="Lists">
/// For every source, one list of each composition it can be served (<see cref="ReferenceListPattern.Servable"/>), every
/// arm a Patient named by at least one inventoried row on the source, so an ignored arm returns another set.
/// </param>
internal sealed record ReferenceWitnessSet(
    IReadOnlyList<(ReferenceWitness A, ReferenceWitness B)> Pairs,
    IReadOnlyDictionary<ShardId, ShardDescriptor> Partners,
    IReadOnlyDictionary<ShardId, IReadOnlyList<(ReferenceListPattern Pattern, ResourceKey[] Keys)>> Lists);
