using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Capabilities.Refresh;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Capabilities.Refresh;

/// <summary>
/// The base compositions a reference list of up to three arms can have on the source it is sent to, given how many owners
/// the registry has: every one is verified on every source, and only these.
/// </summary>
public sealed class ReferenceListPatternTests
{
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");

    public static TheoryData<int, string[]> Registries => new()
    {
        {
            2,
            [
                "own", "F1",
                "own,own", "own,F1", "F1,F1", "own=F1",
                "own,own,own", "own,own,F1", "own,F1,F1", "F1,F1,F1", "own=F1,own", "own=F1,F1",
            ]
        },
        {
            3,
            [
                "own", "F1",
                "own,own", "own,F1", "F1,F1", "F1,F2", "own=F1", "F1=F2",
                "own,own,own", "own,own,F1", "own,F1,F1", "own,F1,F2", "F1,F1,F1", "F1,F1,F2",
                "own=F1,own", "own=F1,F1", "own=F1,F2", "F1=F2,own", "F1=F2,F1", "own=F1=F2",
            ]
        },
        {
            4,
            [
                "own", "F1",
                "own,own", "own,F1", "F1,F1", "F1,F2", "own=F1", "F1=F2",
                "own,own,own", "own,own,F1", "own,F1,F1", "own,F1,F2", "F1,F1,F1", "F1,F1,F2", "F1,F2,F3",
                "own=F1,own", "own=F1,F1", "own=F1,F2", "F1=F2,own", "F1=F2,F1", "F1=F2,F3", "own=F1=F2", "F1=F2=F3",
            ]
        },
    };
    [Theory]
    [MemberData(nameof(Registries))]
    public void EveryServableComposition_IsListedOnce_AndNoOther(int owners, string[] expected)
    {
        string[] patterns = [.. ReferenceListPattern.Servable(owners).Select(p => p.ToString())];

        patterns.ShouldBe(expected);
    }

    [Fact]
    public void AFiveOwnerRegistry_ServesNoNewCompositionOfThree()
    {
        ReferenceListPattern.Servable(5).Select(p => p.ToString()).ShouldBe(ReferenceListPattern.Servable(4).Select(p => p.ToString()));
    }

    // Three ids, keyed under one owner; a source referencing them under every registered base holds every excluded control.
    private static ResourceKey[] Under(string shard) => [Key(shard, "i1"), Key(shard, "i2"), Key(shard, "i3")];

    [Fact]
    public void Draw_TakesDistinctOwnersForDistinctForeignParts_AndDistinctIds()
    {
        ResourceKey[] own = Under("a");
        ResourceKey[] foreign = [.. Under("b"), .. Under("c"), .. Under("d")];

        Render(DrawFor(Pattern("F1,F1,F2"), own, foreign, As("b", "c"), Registry(4)).Keys).ShouldBe(["b/i1", "b/i2", "c/i3"]);
        Render(DrawFor(Pattern("F1,F2,F3"), own, foreign, As("b", "c", "d"), Registry(4)).Keys).ShouldBe(["b/i1", "c/i2", "d/i3"]);
        Render(DrawFor(Pattern("own,F1,F2"), own, foreign, As("b", "c"), Registry(4)).Keys).ShouldBe(["a/i1", "b/i2", "c/i3"]);
    }

    /// <summary>The invariant itself: every id a list names, under every registered base the list leaves out.</summary>
    [Fact]
    public void ExcludedControls_AreEachIdUnderEveryBaseTheListLeavesOut_TheSourcesOwnIncluded()
    {
        ReferenceListPattern.ExcludedControls([Key("b", "x"), Key("b", "y")], Registry(3)).Select(k => $"{k.Shard.Value}/{k.Id.Value}")
            .ShouldBe(["a/x", "c/x", "a/y", "c/y"], ignoreOrder: true);
        ReferenceListPattern.ExcludedControls([Key("a", "x"), Key("b", "x"), Key("c", "x")], Registry(3)).ShouldBeEmpty();
    }

    /// <summary>
    /// Every arm and every excluded control needs every spelling class its lookup matches: a key of the source's own base
    /// both relative and own absolute, another owner's key absolute. A key stored in fewer classes is neither.
    /// </summary>
    [Fact]
    public void IsWitnessed_HoldsArmsAndControlsToEverySpellingClass()
    {
        ShardId a = ShardId.Parse("a");
        var stored = new StoredSpellings(
            a,
            Relative: new HashSet<ResourceKey> { Key("a", "x"), Key("a", "z"), Key("a", "v") },
            Absolute: new HashSet<ResourceKey> { Key("a", "x"), Key("b", "x"), Key("a", "y"), Key("b", "y"), Key("a", "v") });

        ReferenceListPattern.IsWitnessed([Key("a", "x")], Registry(2), stored).ShouldBeTrue();
        ReferenceListPattern.IsWitnessed([Key("b", "x")], Registry(2), stored).ShouldBeTrue();
        ReferenceListPattern.IsWitnessed([Key("a", "y")], Registry(2), stored).ShouldBeFalse("a/y is stored own-absolute only, never relative");
        ReferenceListPattern.IsWitnessed([Key("b", "y")], Registry(2), stored).ShouldBeFalse("its excluded control a/y is stored own-absolute only, never relative");
        ReferenceListPattern.IsWitnessed([Key("a", "z")], Registry(2), stored).ShouldBeFalse("a/z is stored relative only, never own-absolute");
        ReferenceListPattern.IsWitnessed([Key("a", "v")], Registry(2), stored).ShouldBeFalse("its excluded control b/v is not stored absolute");
        Render(Pattern("own", owners: 2).Draw(stored, As(), Registry(2)).Keys).ShouldBe(["a/x"]);
        Render(Pattern("F1", owners: 2).Draw(stored, As("b"), Registry(2)).Keys).ShouldBe(["b/x"]);
    }
    [Fact]
    public void Draw_TakesOnlyIdsStoredUnderEveryRegisteredBase()
    {
        ResourceKey[] own = [Key("a", "solo1"), Key("a", "solo2"), Key("a", "i1"), Key("a", "i2")];
        ResourceKey[] foreign = [Key("b", "i1"), Key("b", "only-b"), Key("c", "i1"), Key("b", "i2")];

        DrawFor(Pattern("own,own", owners: 3), own, foreign, As(), Registry(3)).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Render(DrawFor(Pattern("own", owners: 3), own, foreign, As(), Registry(3)).Keys).ShouldBe(["a/i1"]);
        Render(DrawFor(Pattern("F1", owners: 3), own, foreign, As("c"), Registry(3)).Keys).ShouldBe(["c/i1"]);
        DrawFor(Pattern("own", owners: 3), own, [Key("b", "i1")], As(), Registry(3)).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
    }

    [Fact]
    public void Draw_NeverPutsTwoArmsOnOneId()
    {
        ResourceKey[] own = [Key("a", "i1")];
        ResourceKey[] foreign = [Key("b", "i1"), Key("c", "i1")];

        DrawFor(Pattern("own,F1", owners: 3), own, foreign, As("b"), Registry(3)).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        DrawFor(Pattern("F1,F2", owners: 3), own, foreign, As("b", "c"), Registry(3)).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
    }

    [Fact]
    public void Draw_PutsArmsOfOneGroupOnOneIdUnderDistinctOwners_AndOtherArmsOnOtherIds()
    {
        ResourceKey[] own = Under("a");
        ResourceKey[] foreign = [.. Under("b"), .. Under("c"), .. Under("d")];

        Render(DrawFor(Pattern("own=F1,own"), own, foreign, As("b"), Registry(4)).Keys).ShouldBe(["a/i1", "b/i1", "a/i2"]);
        Render(DrawFor(Pattern("own=F1,F1"), own, foreign, As("b"), Registry(4)).Keys).ShouldBe(["a/i1", "b/i1", "b/i2"]);
        Render(DrawFor(Pattern("F1=F2,F3"), own, foreign, As("b", "c", "d"), Registry(4)).Keys).ShouldBe(["b/i1", "c/i1", "d/i2"]);
        Render(DrawFor(Pattern("F1=F2=F3"), own, foreign, As("b", "c", "d"), Registry(4)).Keys).ShouldBe(["b/i1", "c/i1", "d/i1"]);
    }

    /// <summary>
    /// Two of one other owner's Patients whose ids the source stores only under other owners' bases, never its own, have no
    /// excluded row under the source's base: a backend adding its own rows to such a list would pass. They are never drawn;
    /// once the source stores the ids under its own base too, they are.
    /// </summary>
    [Fact]
    public void Draw_NeedsEveryArmsIdUnderEveryRegisteredBase_TheSourcesOwnIncluded()
    {
        ResourceKey[] foreign = [Key("b", "aa"), Key("b", "bb"), Key("c", "aa"), Key("c", "bb")];

        DrawFor(Pattern("F1,F1", owners: 3), [], foreign, As("b"), Registry(3)).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        Render(DrawFor(Pattern("F1,F1", owners: 3), [Key("a", "aa"), Key("a", "bb")], foreign, As("b"), Registry(3)).Keys).ShouldBe(["b/aa", "b/bb"]);
        Render(DrawFor(Pattern("own=F1", owners: 2), [Key("a", "aa")], [Key("b", "aa")], As("b"), Registry(2)).Keys).ShouldBe(["a/aa", "b/aa"]);
        DrawFor(Pattern("own=F1", owners: 3), [Key("a", "aa")], [Key("b", "aa")], As("b"), Registry(3)).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
    }

    /// <summary>
    /// For every list length and owner composition a registry of two, three or four owners can serve (id-sharing groups
    /// included), under every assignment of other owners, every drawn list holds the witness rule at every arm position,
    /// checked here independently: an own arm has both own spellings stored, a foreign arm its absolute spelling, and every
    /// id is stored on the source under every registered base, in the list or as an excluded row. Ids stored under only some
    /// bases, own ids stored in only one own spelling, and a foreign id stored only in an equivalent spelling all sort first,
    /// so a draw that took any of them would show; three ids stored in every class let every list be drawn.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void EveryDrawnList_ForEveryLengthCompositionAndPosition_HoldsTheWitnessRule(int owners)
    {
        ShardId[] registry = Registry(owners);
        ShardId source = registry[0];
        var relative = new HashSet<ResourceKey>();
        var absolute = new HashSet<ResourceKey>();
        void Store(ShardId owner, string id, bool relativeSpelling, bool absoluteSpelling)
        {
            ResourceKey key = new(owner, Patient, ResourceId.Parse(id));
            if (relativeSpelling && owner == source)
            {
                relative.Add(key);
            }

            if (absoluteSpelling)
            {
                absolute.Add(key);
            }
        }

        for (int mask = 1; mask < (1 << owners) - 1; mask++)
        {
            foreach (ShardId owner in registry.Where((_, i) => (mask & (1 << i)) != 0))
            {
                Store(owner, $"a{mask}", relativeSpelling: true, absoluteSpelling: true);
            }
        }

        foreach ((string id, bool ownRelative, bool ownAbsolute, bool foreignAbsolute) in
            new (string, bool, bool, bool)[] { ("b-abs", false, true, true), ("b-rel", true, false, true), ("b-ver", true, true, false) })
        {
            foreach (ShardId owner in registry)
            {
                Store(owner, id, ownRelative, owner == source ? ownAbsolute : foreignAbsolute);
            }
        }

        foreach (string id in (string[])["full1", "full2", "full3"])
        {
            foreach (ShardId owner in registry)
            {
                Store(owner, id, relativeSpelling: true, absoluteSpelling: true);
            }
        }

        var stored = new StoredSpellings(source, relative, absolute);
        ShardId[] others = [.. registry.Skip(1)];
        int drawn = 0;
        foreach (ReferenceListPattern pattern in ReferenceListPattern.Servable(owners))
        {
            foreach (IReadOnlyList<ShardId> assignment in pattern.Assignments(others))
            {
                (ReferenceListPattern.DrawOutcome outcome, ResourceKey[]? keys) = pattern.Draw(stored, assignment, registry);
                outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Found, pattern.Describe(assignment));
                for (int position = 0; position < keys!.Length; position++)
                {
                    ResourceKey arm = keys[position];
                    string at = $"{pattern.Describe(assignment)} at position {position}";
                    if (arm.Shard == source)
                    {
                        relative.ShouldContain(arm, $"{at}: no relative positive");
                        absolute.ShouldContain(arm, $"{at}: no own-absolute positive");
                    }
                    else
                    {
                        absolute.ShouldContain(arm, $"{at}: no absolute positive");
                    }

                    foreach (ShardId owner in registry)
                    {
                        var control = new ResourceKey(owner, Patient, arm.Id);
                        if (keys.Contains(control))
                        {
                            continue;
                        }

                        if (owner == source)
                        {
                            relative.ShouldContain(control, $"{at}: excluded control {owner.Value}/{arm.Id.Value} has no relative row");
                            absolute.ShouldContain(control, $"{at}: excluded control {owner.Value}/{arm.Id.Value} has no own-absolute row");
                        }
                        else
                        {
                            absolute.ShouldContain(control, $"{at}: excluded control {owner.Value}/{arm.Id.Value} has no absolute row");
                        }
                    }
                }

                drawn++;
            }
        }

        drawn.ShouldBeGreaterThan(ReferenceListPattern.Servable(owners).Count - 1);
    }
    /// <summary>
    /// The served builders order a list's arms by their owner's registry ordinal, then by id. For every shape, assignment and
    /// two registry orders (the source first and last) of two, three and four owners, the arrangements drawn, read back in
    /// that wire order, are exactly the arrangements reachable by sorting the groups' ids every possible way: none missing,
    /// none extra.
    /// </summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void TheDrawnWireArrangements_AreExactlyTheReachableOnes(int owners, bool sourceLast)
    {
        ShardId[] registry = Registry(owners);
        ShardId[] wireOrder = sourceLast ? [.. registry.Skip(1), registry[0]] : registry;
        string[] ids = ["full1", "full2", "full3"];
        StoredSpellings stored = Stored(
            [.. ids.Select(id => Key("a", id))],
            [.. registry.Skip(1).SelectMany(owner => ids.Select(id => Key(owner.Value, id)))]);
        ShardId[] others = [.. registry.Skip(1)];
        foreach (ReferenceListPattern pattern in ReferenceListPattern.Servable(owners))
        {
            foreach (IReadOnlyList<ShardId> assignment in pattern.Assignments(others))
            {
                (int Rank, int Group)[] arms = Arms(pattern, assignment, registry[0]);
                HashSet<string> reachable = [];
                foreach (string[] order in Orderings(ids, arms.Max(arm => arm.Group) + 1))
                {
                    reachable.Add(Wire([.. arms.Select(arm => new ResourceKey(arm.Rank == 0 ? registry[0] : assignment[arm.Rank - 1], Patient, ResourceId.Parse(order[arm.Group])))], registry[0], assignment, wireOrder));
                }

                HashSet<string> drawn = [];
                foreach (int[][] arrangement in pattern.Arrangements(registry[0], assignment, wireOrder))
                {
                    ResourceKey[]? keys = arrangement.Select(order => pattern.Draw(stored, assignment, registry, order).Keys).FirstOrDefault(found => found is not null);
                    keys.ShouldNotBeNull(pattern.Describe(assignment));
                    drawn.Add(Wire(keys, registry[0], assignment, wireOrder)).ShouldBeTrue($"{pattern.Describe(assignment)}: one arrangement drawn twice");
                }

                drawn.ShouldBe(reachable, ignoreOrder: true, pattern.Describe(assignment));
            }
        }
    }

    // The shape's arms, each with its owner rank and group, read back from a list the shape draws over plenty of ids.
    private static (int Rank, int Group)[] Arms(ReferenceListPattern pattern, IReadOnlyList<ShardId> assignment, ShardId source)
    {
        string[] ids = ["g0", "g1", "g2"];
        ResourceKey[] wide = [.. new[] { source }.Concat(assignment).SelectMany(owner => ids.Select(id => new ResourceKey(owner, Patient, ResourceId.Parse(id))))];
        ResourceKey[] keys = pattern.Draw(new StoredSpellings(source, wide.ToHashSet(), wide.ToHashSet()), assignment, [source, .. assignment]).Keys!;
        string[] groups = [.. keys.Select(key => key.Id.Value).Distinct()];
        return [.. keys.Select(key => (key.Shard == source ? 0 : assignment.ToList().IndexOf(key.Shard) + 1, Array.IndexOf(groups, key.Id.Value)))];
    }

    // The wire arrangement of keys as the served builders order them, owner registry ordinal then id, labelled by owner rank
    // and by which ranks share each position's id; never a value.
    private static string Wire(ResourceKey[] keys, ShardId source, IReadOnlyList<ShardId> assignment, ShardId[] wireOrder)
    {
        string Rank(ResourceKey key) => key.Shard == source ? "own" : $"F{assignment.ToList().IndexOf(key.Shard) + 1}";
        return string.Join(';', keys
            .OrderBy(key => Array.IndexOf(wireOrder, key.Shard)).ThenBy(key => key.Id.Value, StringComparer.Ordinal)
            .Select(key => $"{Rank(key)}|{string.Join(',', keys.Where(other => other.Id == key.Id).Select(Rank).Order(StringComparer.Ordinal))}"));
    }

    // Every way to give count groups distinct ids from ids.
    private static IEnumerable<string[]> Orderings(string[] ids, int count) =>
        count == 0 ? [[]] : Orderings(ids, count - 1).SelectMany(prefix => ids.Where(id => !prefix.Contains(id)).Select(id => (string[])[.. prefix, id]));
    [Fact]
    public void Draw_ThatStopsAtItsChoiceBudget_IsOverBudget_NeitherAbsentNorFound()
    {
        ResourceKey[] own = [Key("a", "solo1"), Key("a", "solo2"), Key("a", "i1")];
        ResourceKey[] foreign = [Key("b", "i1"), Key("b", "only-b")];
        ResourceKey[] wide = [.. Under("b"), .. Under("c"), .. Under("d")];

        DrawFor(Pattern("own,own", owners: 2), own, foreign, As(), Registry(2)).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Absent);
        DrawFor(Pattern("own,own", owners: 2), own, foreign, As(), Registry(2), choices: 1).ShouldBe((ReferenceListPattern.DrawOutcome.OverBudget, null));
        DrawFor(Pattern("F1,F2,F3"), Under("a"), wide, As("b", "c", "d"), Registry(4)).Outcome.ShouldBe(ReferenceListPattern.DrawOutcome.Found);
        DrawFor(Pattern("F1,F2,F3"), Under("a"), wide, As("b", "c", "d"), Registry(4), choices: 3).ShouldBe((ReferenceListPattern.DrawOutcome.OverBudget, null));
    }
    /// <summary>
    /// Every concrete assignment of other owners is listed once: shapes naming one other owner get one per other owner, and
    /// assignments giving every group the same owners, such as F1,F2 as b,c and as c,b, are one.
    /// </summary>
    [Fact]
    public void Assignments_ListEveryConcreteCompositionOnce()
    {
        ShardId[] others = As("b", "c", "d");

        Pattern("F1,F1").Assignments(others).Select(a => Pattern("F1,F1").Describe(a)).ShouldBe(["F1,F1 (b,b)", "F1,F1 (c,c)", "F1,F1 (d,d)"]);
        Pattern("F1,F2").Assignments(others).Count().ShouldBe(3);
        Pattern("F1,F1,F2").Assignments(others).Count().ShouldBe(6);
        Pattern("F1,F2,F3").Assignments(others).Count().ShouldBe(1);
        Pattern("own=F1,F2").Assignments(others).Count().ShouldBe(6);
        Pattern("own,own").Assignments(others).ShouldHaveSingleItem().ShouldBeEmpty();
    }

    /// <summary>
    /// Shard ids may contain the label's own separators. Owners <c>a</c>, <c>a,a</c> and <c>a,a,a</c> are three distinct
    /// owners, so every ordered choice of F1 and F2 is its own composition of <c>F1,F1,F2</c>, though some print alike.
    /// </summary>
    [Fact]
    public void Assignments_AreDistinguishedStructurally_NotByTheirLabels()
    {
        ShardId[] others = As("a", "a,a", "a,a,a");

        IReadOnlyList<ShardId>[] assignments = [.. Pattern("F1,F1,F2").Assignments(others)];

        assignments.Select(a => string.Join('|', a.Select(s => s.Value))).ShouldBe(
            ["a|a,a", "a|a,a,a", "a,a|a", "a,a|a,a,a", "a,a,a|a", "a,a,a|a,a"], ignoreOrder: true);
        Pattern("F1=F2").Assignments(others).Count().ShouldBe(3);
    }

    /// <summary>A shape drawn for one other owner never takes another's keys: each assignment is its own composition.</summary>
    [Fact]
    public void Draw_TakesTheAssignedOwnersKeysOnly()
    {
        ResourceKey[] own = Under("a");
        ResourceKey[] foreign = [.. Under("b"), .. Under("c")];

        Render(DrawFor(Pattern("F1,F1", owners: 3), own, foreign, As("b"), Registry(3)).Keys).ShouldBe(["b/i1", "b/i2"]);
        Render(DrawFor(Pattern("F1,F1", owners: 3), own, foreign, As("c"), Registry(3)).Keys).ShouldBe(["c/i1", "c/i2"]);
    }

    /// <summary>
    /// Assignments are produced one at a time: taking the first reads only the owners it names, however many owners the
    /// registry has, so a caller that stops early does no further work.
    /// </summary>
    [Fact]
    public void Assignments_AreProducedLazily()
    {
        var others = new CountingOwners(50);

        Pattern("F1,F2,F3").Assignments(others).First().Count.ShouldBe(3);

        others.Reads.ShouldBeLessThan(10);
    }

    /// <summary>
    /// A cancelled run deadline stops the drawing before any draw, reported as running out rather than absence; a caller's
    /// cancellation propagates instead.
    /// </summary>
    [Fact]
    public void DrawEvery_StopsAtTheDeadline_AndPropagatesTheCallersCancellation()
    {
        IReadOnlyList<ReferenceListPattern> patterns = ReferenceListPattern.Servable(4);
        using var deadline = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        deadline.Cancel();

        ReferenceListPattern.Draws drawn = ReferenceListPattern.DrawEvery(patterns, Stored(Under("a"), [.. Under("b"), .. Under("c"), .. Under("d")]), Registry(4), Registry(4), conclusive: true, caller.Token, deadline.Token);

        drawn.ShouldBe(new ReferenceListPattern.Draws(null, null, RanOut: true));
        caller.Cancel();
        Should.Throw<OperationCanceledException>(() => ReferenceListPattern.DrawEvery(patterns, Stored(Under("a"), Under("b")), Registry(4), Registry(4), conclusive: true, caller.Token, deadline.Token));
    }

    /// <summary>
    /// On a source whose inventory was read to its end, the first assignment no list can be drawn for proves the set absent
    /// and ends the drawing; on a prefix it ends the drawing too, proving nothing. Every assignment drawn gives the lists.
    /// </summary>
    [Fact]
    public void DrawEvery_EndsAtTheFirstMissingAssignment()
    {
        IReadOnlyList<ReferenceListPattern> patterns = ReferenceListPattern.Servable(3);
        ResourceKey[] own = Under("a");
        ResourceKey[] onlyB = Under("b");

        ReferenceListPattern.DrawEvery(patterns, Stored(own, onlyB), Registry(3), Registry(3), conclusive: true, CancellationToken.None, CancellationToken.None)
            .ShouldBe(new ReferenceListPattern.Draws(null, "own", RanOut: false));
        ReferenceListPattern.DrawEvery(patterns, Stored(own, onlyB), Registry(3), Registry(3), conclusive: false, CancellationToken.None, CancellationToken.None)
            .ShouldBe(new ReferenceListPattern.Draws(null, null, RanOut: false));
        ReferenceListPattern.DrawEvery(patterns, Stored(own, [.. onlyB, .. Under("c")]), Registry(3), Registry(3), conclusive: true, CancellationToken.None, CancellationToken.None)
            .Lists.ShouldNotBeNull().Count.ShouldBeGreaterThan(patterns.Count);
    }

    // Other owners that count how often an owner is read.
    private sealed class CountingOwners(int count) : IReadOnlyList<ShardId>
    {
        public int Reads { get; private set; }

        public int Count => count;

        public ShardId this[int index]
        {
            get
            {
                Reads++;
                return ShardId.Parse($"o{index}");
            }
        }

        public IEnumerator<ShardId> GetEnumerator() => Enumerable.Range(0, count).Select(i => this[i]).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    // What source a stores when every own key is stored in both own spellings and every foreign key in its absolute one.
    private static StoredSpellings Stored(IEnumerable<ResourceKey> own, IEnumerable<ResourceKey> foreign)
    {
        HashSet<ResourceKey> ownKeys = [.. own];
        HashSet<ResourceKey> all = [.. ownKeys, .. foreign];
        return new StoredSpellings(ShardId.Parse("a"), ownKeys, all);
    }

    private static (ReferenceListPattern.DrawOutcome Outcome, ResourceKey[]? Keys) DrawFor(
        ReferenceListPattern pattern, IEnumerable<ResourceKey> own, IEnumerable<ResourceKey> foreign, ShardId[] assignment, ShardId[] registry, int? choices = null) =>
        choices is { } limit
            ? pattern.Draw(Stored(own, foreign), assignment, registry, limit)
            : pattern.Draw(Stored(own, foreign), assignment, registry);

    private static ShardId[] As(params string[] shards) => [.. shards.Select(ShardId.Parse)];

    // The registry a, b, c, d, cut to its first owners entries; the source is always a.
    private static ShardId[] Registry(int owners) => [.. "abcd".Take(owners).Select(owner => ShardId.Parse(owner.ToString()))];
    private static string[]? Render(ResourceKey[]? keys) => keys?.Select(k => $"{k.Shard.Value}/{k.Id.Value}").ToArray();
    private static ReferenceListPattern Pattern(string label, int owners = 4) => ReferenceListPattern.Servable(owners).Single(p => p.ToString() == label);

    private static ResourceKey Key(string shard, string id) => new(ShardId.Parse(shard), Patient, ResourceId.Parse(id));
}
