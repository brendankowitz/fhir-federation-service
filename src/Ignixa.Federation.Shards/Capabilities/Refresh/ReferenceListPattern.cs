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
    /// Whether a list may be sent to a source: every arm, and every one of its <see cref="ExcludedControls"/>, is stored there
    /// in every spelling class its lookup must match (<see cref="StoredSpellings.IsPositive"/>): a key of the source's own
    /// base as both its exact relative reference and its own canonical absolute URL, any other owner's key as its exact
    /// canonical absolute URL. An arm so stored is a physical positive of every class at its position; a control so stored is
    /// a row of every class the list must leave out. This is the one check every drawn list, pair lookup and forward-chain
    /// list is held to before it is sent.
    /// </summary>
    /// <param name="list">The list's keys.</param>
    /// <param name="registered">Every registered owner.</param>
    /// <param name="stored">What the source stores, by spelling class.</param>
    public static bool IsWitnessed(IReadOnlyCollection<ResourceKey> list, IReadOnlyList<ShardId> registered, StoredSpellings stored) =>
        list.All(stored.IsPositive) && ExcludedControls(list, registered).All(stored.IsPositive);

    /// <summary>
    /// Draws one list of this shape from what a source stores, or says it cannot supply one, or that the search stopped at
    /// its choice budget first. Arms of one group share an id and name distinct owners, arms of different groups have
    /// distinct ids, and the list must pass <see cref="IsWitnessed"/>: every arm and every excluded control stored in every
    /// spelling class its lookup must match.
    /// </summary>
    /// <param name="stored">What the source stores, by spelling class.</param>
    /// <param name="assignment">The other owner each rank names: <c>F1</c> the first, and so on; one of <see cref="Assignments"/>.</param>
    /// <param name="registered">Every registered owner, the source included.</param>
    /// <returns>The outcome, and the keys in the shape's arm order when one was drawn.</returns>
    /// <param name="idOrder">For each group, its rank among the groups' ids in ordinal order, so the served builders put the arms in
    /// one wire arrangement (<see cref="Arrangements"/>); <see langword="null"/> for any.</param>
    public (DrawOutcome Outcome, ResourceKey[]? Keys) Draw(StoredSpellings stored, IReadOnlyList<ShardId> assignment, IReadOnlyList<ShardId> registered, int[]? idOrder = null) =>
        Draw(stored, assignment, registered, SearchBudget, idOrder);

    /// <summary>Draws one list as <see cref="Draw(StoredSpellings, IReadOnlyList{ShardId}, IReadOnlyList{ShardId}, int[])"/> does, exploring at most <paramref name="choices"/> choices.</summary>
    internal (DrawOutcome Outcome, ResourceKey[]? Keys) Draw(StoredSpellings stored, IReadOnlyList<ShardId> assignment, IReadOnlyList<ShardId> registered, int choices, int[]? idOrder = null)
    {
        if (assignment.Count != Others)
        {
            throw new ArgumentException("The assignment names one other owner per rank of the shape.", nameof(assignment));
        }

        (ResourceKey[] own, ResourceKey[] foreign) = stored.Positives();

        // Only an arm whose id the source stores under every registered base, in every spelling class, can meet the invariant,
        // whatever list it is in: the others are never tried. The drawn list is still held to the invariant itself.
        bool Complete(ResourceKey key) => IsWitnessed([key], registered, stored);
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
                return IsWitnessed(chosen, registered, stored);
            }

            int rank = arms[arm].Rank;
            return ChooseFrom(arm, rank == 0 ? ownCandidates : owners[rank - 1]);
        }

        // Whether binding group to id keeps every bound group's id in the requested ordinal order.
        bool InOrder(int group, string id) =>
            idOrder is null || boundId.All(bound => (idOrder[group] < idOrder[bound.Key]) == (string.CompareOrdinal(id, bound.Value) < 0));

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
                    : !boundId.ContainsValue(id) && InOrder(group, id);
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
    /// The distinct wire arrangements the served builders can give this shape under <paramref name="assignment"/>: they put a
    /// list's arms in order of their owner's registry ordinal, then of their id, ordinally, so which arm sits at which
    /// position depends on the owners' registry order and on how the groups' ids sort against each other. Each arrangement is
    /// returned with every order of the groups' ids that produces it; groups of the same shape are interchangeable, so orders
    /// that only swap them are one arrangement.
    /// </summary>
    /// <param name="source">The owner the list is sent to.</param>
    /// <param name="assignment">The other owner each rank names.</param>
    /// <param name="wireOrder">Every registered owner in registry order, the order the builders sort owners in.</param>
    /// <returns>For each arrangement, the id orders (each group's rank among the groups' ids) that produce it.</returns>
    public IReadOnlyList<int[][]> Arrangements(ShardId source, IReadOnlyList<ShardId> assignment, IReadOnlyList<ShardId> wireOrder)
    {
        int OwnerOrdinal(int rank)
        {
            ShardId owner = rank == 0 ? source : assignment[rank - 1];
            for (int ordinal = 0; ordinal < wireOrder.Count; ordinal++)
            {
                if (wireOrder[ordinal] == owner)
                {
                    return ordinal;
                }
            }

            throw new ArgumentException("Every owner the list names is registered.", nameof(wireOrder));
        }

        (int Rank, int Group)[] arms = [.. _groups.SelectMany((group, index) => group.Select(rank => (rank, index)))];
        var arrangements = new Dictionary<ImmutableArray<ImmutableArray<int>>, List<int[]>>(GroupOrder.Instance);
        foreach (int[] idOrder in Permutations(_groups.Length))
        {
            ImmutableArray<ImmutableArray<int>> wire =
            [
                .. arms.OrderBy(arm => OwnerOrdinal(arm.Rank)).ThenBy(arm => idOrder[arm.Group])
                    .Select(arm => ImmutableArray.Create([arm.Rank, .. _groups[arm.Group]])),
            ];
            if (!arrangements.TryGetValue(wire, out List<int[]>? orders))
            {
                arrangements.Add(wire, orders = []);
            }

            orders.Add(idOrder);
        }

        return [.. arrangements.Values.Select(orders => orders.ToArray())];
    }
    /// <summary>
    /// Draws a list of every one of <paramref name="patterns"/> under every assignment of the other registered owners, for one
    /// source, and stops at the first assignment no list can be drawn for: on a source whose inventories were read to their
    /// end that proves the witness set absent, otherwise it proves nothing. Every assignment is a unit of work bounded by its
    /// own choice limit, and the run's deadline is observed before each: once it has passed the drawing stops as running out.
    /// </summary>
    /// <param name="patterns">The shapes the source can be served.</param>
    /// <param name="stored">What the source stores, by spelling class.</param>
    /// <param name="registered">Every registered owner, the source included, in canonical order.</param>
    /// <param name="wireOrder">Every registered owner in registry order, the order the served builders sort owners in.</param>
    /// <param name="conclusive">Whether the source's inventories were read to their end.</param>
    /// <param name="caller">The caller's token; its cancellation propagates.</param>
    /// <param name="deadline">The run's elapsed token; its cancellation stops the drawing as running out.</param>
    /// <returns>Every list, or the proven-absent composition, or neither, with whether a limit stopped the drawing.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    public static Draws DrawEvery(
        IReadOnlyList<ReferenceListPattern> patterns,
        StoredSpellings stored,
        IReadOnlyList<ShardId> registered,
        IReadOnlyList<ShardId> wireOrder,
        bool conclusive,
        CancellationToken caller,
        CancellationToken deadline)
    {
        ShardId[] others = [.. registered.Where(owner => owner != stored.Source)];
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

                // Every wire arrangement the builders can give this composition is its own list: a backend may treat an arm
                // differently by where it sits. One drawn under any id order that produces the arrangement covers it.
                IReadOnlyList<int[][]> arrangements = pattern.Arrangements(stored.Source, assignment, wireOrder);
                for (int arrangement = 0; arrangement < arrangements.Count; arrangement++)
                {
                    DrawOutcome outcome = DrawOutcome.Absent;
                    foreach (int[] idOrder in arrangements[arrangement])
                    {
                        (DrawOutcome tried, ResourceKey[]? keys) = pattern.Draw(stored, assignment, registered, idOrder);
                        if (tried == DrawOutcome.Found)
                        {
                            drawn.Add((pattern, keys!));
                            outcome = DrawOutcome.Found;
                            break;
                        }

                        outcome = tried == DrawOutcome.OverBudget ? DrawOutcome.OverBudget : outcome;
                    }

                    if (outcome == DrawOutcome.Absent)
                    {
                        string described = arrangements.Count == 1 ? pattern.Describe(assignment) : $"{pattern.Describe(assignment)} arrangement {arrangement + 1} of {arrangements.Count}";
                        return new Draws(null, conclusive ? described : null, ranOut);
                    }

                    if (outcome == DrawOutcome.OverBudget)
                    {
                        // A draw that ran out proves nothing; on a complete inventory a later one may still prove absence.
                        ranOut = true;
                        if (!conclusive)
                        {
                            return new Draws(null, null, RanOut: true);
                        }
                    }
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