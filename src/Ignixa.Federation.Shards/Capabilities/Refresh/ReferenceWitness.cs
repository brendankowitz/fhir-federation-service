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
/// <param name="Lists">For every source, the Patients it stores references to, from which its lists of up to three are drawn.</param>
internal sealed record ReferenceWitnessSet(
    IReadOnlyList<(ReferenceWitness A, ReferenceWitness B)> Pairs,
    IReadOnlyDictionary<ShardId, ShardDescriptor> Partners,
    IReadOnlyDictionary<ShardId, ReferenceListWitness> Lists);

/// <summary>
/// The Patients one source stores references to: <see cref="Own"/> of its own and <see cref="Foreign"/> of other owners,
/// <see cref="ReferencePathTerms.MaxReferenceAlternatives"/> of each in canonical order, and, when the registry has three or
/// more owners, <see cref="AcrossOwners"/>: one of its own and one each of two other owners'. Every one is named by at least
/// one inventoried row on the source, so each arm of a list drawn from them has a row of its own.
/// </summary>
/// <param name="Own">Keys the source owns.</param>
/// <param name="Foreign">Keys other owners own.</param>
/// <param name="AcrossOwners">A list naming three different owners, or <see langword="null"/> when the registry cannot serve one.</param>
internal sealed record ReferenceListWitness(IReadOnlyList<ResourceKey> Own, IReadOnlyList<ResourceKey> Foreign, IReadOnlyList<ResourceKey>? AcrossOwners)
{
    /// <summary>
    /// Gets every list the source is verified with: own-only and all-foreign lists of one to three keys, two mixed lists of
    /// three, and the list across three owners when there is one.
    /// </summary>
    public IEnumerable<ResourceKey[]> Lists()
    {
        for (int length = 1; length <= ReferencePathTerms.MaxReferenceAlternatives; length++)
        {
            yield return [.. Own.Take(length)];
            yield return [.. Foreign.Take(length)];
        }

        yield return [Own[0], Own[1], Foreign[0]];
        yield return [Own[0], Foreign[0], Foreign[1]];
        if (AcrossOwners is not null)
        {
            yield return [.. AcrossOwners];
        }
    }
}
