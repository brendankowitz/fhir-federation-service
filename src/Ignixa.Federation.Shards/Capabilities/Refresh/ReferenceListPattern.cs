using System.Collections.Immutable;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// One shape a generated reference list can have on the source it is sent to: which owner each arm names, the source's own
/// or one of the distinct other owners, and which arms share a bare id. <c>own,F1,F1</c> is one own Patient and two of one
/// other owner's, all with distinct ids; <c>own=F1,F2</c> is the same id under the source's base and another owner's, plus
/// another id under a third owner's base.
/// </summary>
/// <remarks>
/// A backend may treat lists of different shapes differently, so certifying lists of up to
/// <see cref="ReferencePathTerms.MaxReferenceAlternatives"/> arms means verifying every shape a source can be served, not one
/// list per length. A served revinclude page can hold the same id from several owners beside other Patients, so arms that
/// share a bare id are shapes of their own: a backend that collapses alternatives by bare id drops an arm only there.
/// </remarks>
internal sealed record ReferenceListPattern
{
    // The most choices one draw explores before giving up; an inventory has at most a few dozen referenced Patients.
    private const int SearchBudget = 100_000;

    /// <summary>What drawing every shape under every assignment established for one source.</summary>
    /// <param name="Lists">Every list, when every assignment was drawn; otherwise <see langword="null"/>.</param>
    /// <param name="Absent">The composition proven absent on a source read to its end; otherwise <see langword="null"/>.</param>
    /// <param name="RanOut">Whether a choice limit or the run's deadline stopped the drawing before it could decide.</param>
    public sealed record Draws(IReadOnlyList<(ReferenceListPattern Pattern, ResourceKey[] Keys)>? Lists, string? Absent, bool RanOut);

    /// <summary>What a draw established about a shape on one source.</summary>
    public enum DrawOutcome
    {
        /// <summary>A list was drawn.</summary>
        Found,

        /// <summary>Every candidate was tried and none fits: the referenced Patients cannot supply the shape.</summary>
        Absent,

        /// <summary>The search stopped at its choice budget before trying every candidate: nothing is proven absent.</summary>
        OverBudget,
    }

    // Arms sharing a bare id, each a group of owner ranks: 0 the source, k > 0 the kth distinct other owner. Canonical:
    // larger groups first, then by their ranks; within a group, ranks ascending.
    private readonly ImmutableArray<ImmutableArray<int>> _groups;

    private ReferenceListPattern(ImmutableArray<ImmutableArray<int>> groups) => _groups = groups;

    /// <summary>Gets the number of arms.</summary>
    public int Length => _groups.Sum(group => group.Length);

    /// <summary>Gets the number of distinct other owners the shape names.</summary>
    public int Others => _groups.SelectMany(group => group).Where(rank => rank > 0).Distinct().Count();

    /// <summary>
    /// Every shape of one to <see cref="ReferencePathTerms.MaxReferenceAlternatives"/> arms a source in a registry of
    /// <paramref name="owners"/> owners can be served: each names at most <paramref name="owners"/> - 1 other owners, and
    /// arms sharing an id name distinct owners.
    /// </summary>
    /// <param name="owners">The number of registered owners; at least two.</param>
    /// <returns>The shapes, shorter lists first; then those with distinct ids, then fewer distinct ids; then more own arms
    /// first.</returns>
    public static IReadOnlyList<ReferenceListPattern> Servable(int owners)
    {
        var patterns = new List<ReferenceListPattern>();
        for (int length = 1; length <= ReferencePathTerms.MaxReferenceAlternatives; length++)
        {
            var shapes = new HashSet<ReferenceListPattern>();
            foreach (int[] ids in IdPartitions(length))
            {
                foreach (int[] ranks in Ranks(length))
                {
                    if (Shape(ids, ranks) is { } shape && shape.Others <= owners - 1)
                    {
                        shapes.Add(shape);
                    }
                }
            }

            patterns.AddRange(shapes.OrderByDescending(shape => shape._groups.Length).ThenBy(shape => shape._groups, GroupOrder.Instance));
        }

        return patterns;
    }

    /// <summary>
    /// The excluded controls a reference list sent to a source must have stored on that source: for every id the list
    /// names, that id under every registered owner's base the list does not name it under, the source's own included. A
    /// backend that ignores the base, adds the source's own rows, merges arms by id or drops an arm then returns another
    /// set. This is the one statement of the invariant; drawing and verification both hold every list to it.
    /// </summary>
    /// <param name="list">The list's keys.</param>
    /// <param name="registered">Every registered owner.</param>
    /// <returns>The keys the source must store a reference to and the list must leave out.</returns>
    public static IEnumerable<ResourceKey> ExcludedControls(IReadOnlyCollection<ResourceKey> list, IReadOnlyList<ShardId> registered) =>
        list.Select(key => (key.Type, key.Id)).Distinct()
            .SelectMany(named => registered.Select(owner => new ResourceKey(owner, named.Type, named.Id)))
            .Where(control => !list.Contains(control));

    /// <summary>
    /// Whether a list may be sent to a source: every arm has an exact positive on it, a stored row in a spelling the served
    /// request emits or certifiably matches (<paramref name="positives"/>), and every one of its
    /// <see cref="ExcludedControls"/> is stored on it in any spelling that names it (<paramref name="controls"/>). This is
    /// the one check every drawn list, pair lookup and forward-chain list is held to before it is sent.
    /// </summary>
    /// <param name="list">The list's keys.</param>
    /// <param name="registered">Every registered owner.</param>
    /// <param name="positives">What the source stores in an exact spelling (<see cref="ReferenceInventory.ExactlyReferenced"/>).</param>
    /// <param name="controls">What the source stores in any spelling that names it (<see cref="ReferenceInventory.Referenced"/>).</param>
    public static bool IsWitnessed(
        IReadOnlyCollection<ResourceKey> list, IReadOnlyList<ShardId> registered, IReadOnlySet<ResourceKey> positives, IReadOnlySet<ResourceKey> controls) =>
        list.All(positives.Contains) && ExcludedControls(list, registered).All(controls.Contains);

    /// <summary>
    /// Draws one list of this shape from the Patients a source stores references to, or says they cannot supply it, or that
    /// the search stopped at its choice budget first. Arms of one group share an id and name distinct owners, arms of
    /// different groups have distinct ids, and every arm is a referenced Patient, so every arm has a row of its own; the
    /// list must also have every one of its <see cref="ExcludedControls"/> stored on the source (<see cref="IsWitnessed"/>).
    /// </summary>
    /// <param name="own">The source's own keys it stores an exact positive for, in canonical order.</param>
    /// <param name="foreign">Other owners' keys it stores an exact positive for, in canonical order.</param>
    /// <param name="assignment">The other owner each rank names: <c>F1</c> the first, and so on; one of <see cref="Assignments"/>.</param>
    /// <param name="registered">Every registered owner, the source included.</param>
    /// <param name="controls">Every key the source stores in any spelling; <see langword="null"/> when that is exactly <paramref name="own"/> and <paramref name="foreign"/>.</param>
    /// <returns>The outcome, and the keys in the shape's arm order when one was drawn.</returns>
    public (DrawOutcome Outcome, ResourceKey[]? Keys) Draw(
        IReadOnlyList<ResourceKey> own, IReadOnlyList<ResourceKey> foreign, IReadOnlyList<ShardId> assignment, IReadOnlyList<ShardId> registered, IReadOnlySet<ResourceKey>? controls = null) =>
        Draw(own, foreign, assignment, registered, SearchBudget, controls);

    /// <summary>Draws one list as <see cref="Draw(IReadOnlyList{ResourceKey}, IReadOnlyList{ResourceKey}, IReadOnlyList{ShardId}, IReadOnlyList{ShardId}, IReadOnlySet{ResourceKey})"/> does, exploring at most <paramref name="choices"/> choices.</summary>
    internal (DrawOutcome Outcome, ResourceKey[]? Keys) Draw(
        IReadOnlyList<ResourceKey> own, IReadOnlyList<ResourceKey> foreign, IReadOnlyList<ShardId> assignment, IReadOnlyList<ShardId> registered, int choices, IReadOnlySet<ResourceKey>? controls = null)
    {
        if (assignment.Count != Others)
        {
            throw new ArgumentException("The assignment names one other owner per rank of the shape.", nameof(assignment));
        }

        HashSet<ResourceKey> positives = [.. own, .. foreign];
        IReadOnlySet<ResourceKey> stored = controls ?? positives;

        // Only an arm whose id the source stores under every registered base can meet the invariant, whatever list it is in:
        // the others are never tried. The drawn list is still held to the invariant itself.
        bool Complete(ResourceKey key) => IsWitnessed([key], registered, positives, stored);
        ResourceKey[] ownCandidates = [.. own.Where(Complete)];
        ResourceKey[][] owners = [.. assignment.Select(shard => foreign.Where(key => key.Shard == shard && Complete(key)).ToArray())];

        (int Rank, int Group)[] arms = [.. _groups.SelectMany((group, index) => group.Select(rank => (rank, index)))];
        var chosen = new ResourceKey[arms.Length];
        var picked = new int[arms.Length];
        var boundId = new Dictionary<int, string>();
        int budget = choices;
        if (Choose(0))
        {
            return (DrawOutcome.Found, chosen);
        }

        // A search that ran out may have left candidates untried; only one that ended within its budget tried them all.
        return (budget > 0 ? DrawOutcome.Absent : DrawOutcome.OverBudget, null);

        bool Choose(int arm)
        {
            if (arm == arms.Length)
            {
                return IsWitnessed(chosen, registered, positives, stored);
            }

            int rank = arms[arm].Rank;
            return ChooseFrom(arm, rank == 0 ? ownCandidates : owners[rank - 1]);
        }

        // A singleton arm after another singleton of the same owner takes a later key, so each set is tried once.
        bool ChooseFrom(int arm, ResourceKey[] keys)
        {
            (int rank, int group) = arms[arm];
            bool follows = arm > 0 && arms[arm - 1].Rank == rank && _groups[group].Length == 1 && _groups[arms[arm - 1].Group].Length == 1;
            for (int i = follows ? picked[arm - 1] + 1 : 0; i < keys.Length && --budget > 0; i++)
            {
                string id = keys[i].Id.Value;
                bool fits = boundId.TryGetValue(group, out string? shared)
                    ? shared == id
                    : !boundId.ContainsValue(id);
                if (!fits)
                {
                    continue;
                }

                bool binds = !boundId.ContainsKey(group);
                boundId[group] = id;
                chosen[arm] = keys[i];
                picked[arm] = i;
                if (Choose(arm + 1))
                {
                    return true;
                }

                if (binds)
                {
                    boundId.Remove(group);
                }
            }

            return false;
        }
    }
    /// <summary>
    /// Every concrete assignment of <paramref name="others"/> to this shape's other-owner ranks, each naming distinct owners,
    /// one per distinct list composition: two assignments are kept apart unless they give every group of arms the same
    /// owners, as <c>F1,F2</c> naming west then north and north then west do.
    /// </summary>
    /// <param name="others">The owners other than the source, in canonical order.</param>
    /// <returns>The assignments in canonical order, produced one at a time; none when there are too few other owners.</returns>
    public IEnumerable<IReadOnlyList<ShardId>> Assignments(IReadOnlyList<ShardId> others)
    {
        // Two assignments are the same composition when every group names the same owners: compared structurally, by the
        // owners' positions with the source as -1, never by a printed label, since shard ids may contain its separators.
        var seen = new HashSet<ImmutableArray<ImmutableArray<int>>>(GroupOrder.Instance);
        foreach (int[] picks in Injections(Others, others.Count))
        {
            ShardId[] assignment = [.. picks.Select(index => others[index])];
            ImmutableArray<ImmutableArray<int>> composition =
            [
                .. _groups.Select(group => group.Select(rank => rank == 0 ? -1 : picks[rank - 1]).Order().ToImmutableArray()).Order(GroupOrder.Instance),
            ];
            if (seen.Add(composition))
            {
                yield return assignment;
            }
        }
    }

    /// <summary>
    /// Draws a list of every one of <paramref name="patterns"/> under every assignment of the other registered owners, for one
    /// source, and stops at the first assignment no list can be drawn for: on a source whose inventories were read to their
    /// end that proves the witness set absent, otherwise it proves nothing. Every assignment is a unit of work bounded by its
    /// own choice limit, and the run's deadline is observed before each: once it has passed the drawing stops as running out.
    /// </summary>
    /// <param name="patterns">The shapes the source can be served.</param>
    /// <param name="source">The owner the lists are sent to.</param>
    /// <param name="own">The source's own keys it stores an exact positive for, in canonical order.</param>
    /// <param name="foreign">Other owners' keys it stores an exact positive for, in canonical order.</param>
    /// <param name="registered">Every registered owner, the source included, in canonical order.</param>
    /// <param name="conclusive">Whether the source's inventories were read to their end.</param>
    /// <param name="caller">The caller's token; its cancellation propagates.</param>
    /// <param name="deadline">The run's elapsed token; its cancellation stops the drawing as running out.</param>
    /// <param name="controls">Every key the source stores in any spelling; <see langword="null"/> when that is exactly <paramref name="own"/> and <paramref name="foreign"/>.</param>
    /// <returns>Every list, or the proven-absent composition, or neither, with whether a limit stopped the drawing.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    public static Draws DrawEvery(
        IReadOnlyList<ReferenceListPattern> patterns,
        ShardId source,
        IReadOnlyList<ResourceKey> own,
        IReadOnlyList<ResourceKey> foreign,
        IReadOnlyList<ShardId> registered,
        bool conclusive,
        CancellationToken caller,
        CancellationToken deadline,
        IReadOnlySet<ResourceKey>? controls = null)
    {
        ShardId[] others = [.. registered.Where(owner => owner != source)];
        var drawn = new List<(ReferenceListPattern Pattern, ResourceKey[] Keys)>(patterns.Count);
        bool ranOut = false;
        foreach (ReferenceListPattern pattern in patterns)
        {
            foreach (IReadOnlyList<ShardId> assignment in pattern.Assignments(others))
            {
                if (deadline.IsCancellationRequested)
                {
                    caller.ThrowIfCancellationRequested();
                    return new Draws(null, null, RanOut: true);
                }

                switch (pattern.Draw(own, foreign, assignment, registered, controls))
                {
                    case (DrawOutcome.Found, { } keys):
                        drawn.Add((pattern, keys));
                        break;
                    case (DrawOutcome.Absent, _):
                        return new Draws(null, conclusive ? pattern.Describe(assignment) : null, ranOut);
                    default:
                        // A draw that ran out proves nothing; on a complete inventory a later assignment may still prove absence.
                        ranOut = true;
                        if (!conclusive)
                        {
                            return new Draws(null, null, RanOut: true);
                        }

                        break;
                }
            }
        }

        return ranOut ? new Draws(null, null, RanOut: true) : new Draws(drawn, null, RanOut: false);
    }

    /// <summary>
    /// Returns a label of one concrete composition of this shape for diagnostics, such as <c>own,F1,F1 (own,west,west)</c>,
    /// naming owners by shard id only. It is not an identity: shard ids may contain its separators.
    /// </summary>
    public string Describe(IReadOnlyList<ShardId> assignment)
    {
        if (assignment.Count == 0)
        {
            return ToString();
        }

        string composition = string.Join(',', _groups
            .Select(group => string.Join('=', group.Select(rank => rank == 0 ? "own" : assignment[rank - 1].Value).Order(StringComparer.Ordinal)))
            .Order(StringComparer.Ordinal));
        return $"{this} ({composition})";
    }

    // Every sequence of count distinct indexes below size.
    private static IEnumerable<int[]> Injections(int count, int size) =>
        count == 0
            ? [[]]
            : Injections(count - 1, size).SelectMany(prefix => Enumerable.Range(0, size).Where(index => !prefix.Contains(index)).Select(index => (int[])[.. prefix, index]));

    /// <summary>
    /// Returns the fixed label of the shape, such as <c>own,F1,F1</c> or <c>own=F1,F2</c>, arms sharing an id joined by
    /// <c>=</c>; never a value.
    /// </summary>
    public override string ToString() =>
        string.Join(',', _groups.Select(group => string.Join('=', group.Select(rank => rank == 0 ? "own" : $"F{rank}"))));

    /// <summary>Gets whether <paramref name="other"/> is the same shape: the same groups of the same ranks.</summary>
    public bool Equals(ReferenceListPattern? other) => other is not null && GroupOrder.Instance.Equals(_groups, other._groups);

    /// <inheritdoc/>
    public override int GetHashCode() => GroupOrder.Instance.GetHashCode(_groups);

    // The canonical shape of arms with these id classes and owner ranks, or null when two arms of one id name one owner.
    // Other owners are anonymous, so of every renumbering of them the least ordered is kept.
    private static ReferenceListPattern? Shape(int[] ids, int[] ranks)
    {
        int[] others = [.. ranks.Where(rank => rank > 0).Distinct().Order()];
        ReferenceListPattern? least = null;
        foreach (int[] renumbering in Permutations(others.Length))
        {
            ImmutableArray<ImmutableArray<int>> groups =
            [
                .. Enumerable.Range(0, ranks.Length)
                    .GroupBy(arm => ids[arm])
                    .Select(group => group.Select(arm => ranks[arm] == 0 ? 0 : renumbering[Array.IndexOf(others, ranks[arm])] + 1).Order().ToImmutableArray())
                    .Order(GroupOrder.Instance),
            ];
            if (groups.Any(group => group.Distinct().Count() != group.Length))
            {
                return null;
            }

            var shape = new ReferenceListPattern(groups);
            if (least is null || GroupOrder.Instance.Compare(shape._groups, least._groups) < 0)
            {
                least = shape;
            }
        }

        return least;
    }

    // Every partition of length arms into id classes, numbered in order of first appearance.
    private static IEnumerable<int[]> IdPartitions(int length) => Growth(length);

    // Every owner rank per arm: 0 the source, or another owner numbered in order of first appearance.
    private static IEnumerable<int[]> Ranks(int length) => Growth(length).SelectMany(foreign =>
        Subsets(length).Select(isOwn => foreign.Select((rank, arm) => isOwn[arm] ? 0 : rank + 1).ToArray()));

    // Restricted growth strings: each position takes a number already used or the next unused one.
    private static IEnumerable<int[]> Growth(int length)
    {
        IEnumerable<int[]> strings = [[]];
        for (int position = 0; position < length; position++)
        {
            strings = strings.SelectMany(prefix => Enumerable.Range(0, (prefix.Length == 0 ? 0 : prefix.Max() + 1) + 1).Select(next => (int[])[.. prefix, next]));
        }

        return strings;
    }

    private static IEnumerable<bool[]> Subsets(int length) =>
        Enumerable.Range(0, 1 << length).Select(mask => Enumerable.Range(0, length).Select(arm => (mask & (1 << arm)) != 0).ToArray());

    private static IEnumerable<int[]> Permutations(int count) =>
        count == 0
            ? [[]]
            : Permutations(count - 1).SelectMany(rest => Enumerable.Range(0, count).Select(at => (int[])[.. rest[..at], count - 1, .. rest[at..]]));

    // Structural order and equality of groups of integers: a group before another when larger, then by its integers in
    // order; a list of groups by its groups in order, then by length. Compares values, never a printed form.
    private sealed class GroupOrder :
        IComparer<ImmutableArray<int>>, IComparer<ImmutableArray<ImmutableArray<int>>>, IEqualityComparer<ImmutableArray<ImmutableArray<int>>>
    {
        public static GroupOrder Instance { get; } = new();

        public int Compare(ImmutableArray<int> x, ImmutableArray<int> y)
        {
            int byLength = y.Length.CompareTo(x.Length);
            if (byLength != 0)
            {
                return byLength;
            }

            for (int i = 0; i < x.Length; i++)
            {
                int byValue = x[i].CompareTo(y[i]);
                if (byValue != 0)
                {
                    return byValue;
                }
            }

            return 0;
        }

        public int Compare(ImmutableArray<ImmutableArray<int>> x, ImmutableArray<ImmutableArray<int>> y)
        {
            for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
            {
                int byGroup = Compare(x[i], y[i]);
                if (byGroup != 0)
                {
                    return byGroup;
                }
            }

            return x.Length.CompareTo(y.Length);
        }

        public bool Equals(ImmutableArray<ImmutableArray<int>> x, ImmutableArray<ImmutableArray<int>> y) => Compare(x, y) == 0;

        public int GetHashCode(ImmutableArray<ImmutableArray<int>> groups)
        {
            var hash = new HashCode();
            hash.Add(groups.Length);
            foreach (ImmutableArray<int> group in groups)
            {
                hash.Add(group.Length);
                foreach (int value in group)
                {
                    hash.Add(value);
                }
            }

            return hash.ToHashCode();
        }
    }
}