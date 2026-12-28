using System.Reflection;
using System.Security.Cryptography;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

public sealed class EvidenceRecordTests
{
    private static readonly Target Target = new(ShardAlias.Parse("k7q2"), 1, 1);
    private static readonly Guid Activation = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Attempt = Guid.NewGuid();
    private static readonly string Zeroes = new('0', 64);
    private static readonly string Chained = new('a', 64);
    private static readonly string Key = new('c', 64);
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 1, 2, 3, TimeSpan.Zero);

    [Fact]
    public void Commit_TakesDraftsWithoutPredecessorAndWriterTakesBoundRecords()
    {
        Type input = typeof(IPlacementUnitOfWork).GetMethod("CommitAsync")!.GetParameters()[0].ParameterType;
        input.ShouldBe(typeof(IReadOnlyList<EvidenceDraft>));
        typeof(EvidenceDraft).GetProperty("PrevHash").ShouldBeNull();
        typeof(IEvidenceWriter).GetMethod("AppendAsync")!.GetParameters()[0].ParameterType.ShouldBe(typeof(EvidenceRecord));
        EvidenceRecord record = Make();
        record.AttemptId.ShouldBe(Attempt);
        Should.Throw<ArgumentException>(() => new EvidenceRecord(record.Draft, Guid.Empty, Zeroes));
        new EvidenceRecord(record.Draft, Guid.NewGuid(), Zeroes).ShouldNotBe(record);
    }

    private static EvidenceRecord Make(
        EvidenceStream stream = EvidenceStream.Placement,
        string? recordKey = null,
        string transition = "Assigned",
        Guid? activation = null,
        long sequence = 1,
        string? prevHash = null,
        DateTimeOffset? utc = null,
        IReadOnlyDictionary<string, string>? facts = null) =>
        new(new EvidenceDraft(stream, recordKey ?? Key, transition, Target, activation ?? Activation, sequence, utc ?? Now,
            facts ?? new Dictionary<string, string>()), Attempt, prevHash ?? (sequence == 1 ? Zeroes : Chained));

    [Fact]
    public void Bind_UsesTheActualReceiptOnlyAtTheImmediatelyPrecedingLogicalPosition()
    {
        string keyHash = Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(Key)));
        var draft = new EvidenceDraft(EvidenceStream.Ledger, Key, EvidenceTransitions.Dispatched,
            Target, Activation, 2, Now, new Dictionary<string, string>());
        string path = $"attempts/{Attempt:D}/ledger/{keyHash}/0000000001.json";
        var adopted = new EvidenceReceipt(path, new string('b', 64));
        draft.Bind(Attempt, adopted).PrevHash.ShouldBe(adopted.ContentHash);
        draft.Bind(Guid.NewGuid(), adopted).PrevHash.ShouldBe(adopted.ContentHash);
        Make().Draft.Bind(Attempt, null).PrevHash.ShouldBe(Zeroes);
        Should.Throw<ArgumentException>(() => Make().Draft.Bind(Attempt, adopted));
        Should.Throw<ArgumentException>(() => draft.Bind(Attempt, null));
        foreach (string wrong in new[]
        {
            path.Replace("ledger", "placement", StringComparison.Ordinal),
            path.Replace(keyHash, Chained, StringComparison.Ordinal),
            path.Replace("0000000001", "0000000002", StringComparison.Ordinal),
        })
        {
            Should.Throw<ArgumentException>(() => draft.Bind(Attempt, new EvidenceReceipt(wrong, Chained)));
        }
    }

    [Fact]
    public void Constructor_AcceptsEveryKnownTransitionOfItsStream()
    {
        // Each at a sequence the placement sequence rule allows (#169).
        foreach ((string t, long sequence) in new[]
        {
            ("Assigned", 1L), ("Reserved", 1L), ("Registered", 1L), ("Committed", 2L), ("Retired", 3L),
            ("Quarantined", 3L), ("QuarantineCleared", 4L),
        })
        {
            Make(EvidenceStream.Placement, transition: t, sequence: sequence).Transition.ShouldBe(t);
        }

        foreach (string t in new[] { "Claimed", "Dispatched", "Completed", "Unknown", "Resolved" })
        {
            Make(EvidenceStream.Ledger, transition: t).Transition.ShouldBe(t);
        }

        Make(EvidenceStream.Ledger, transition: "Administered", sequence: 2).Transition.ShouldBe("Administered");
    }

    [Theory]
    [InlineData(EvidenceTransitions.Reserved)]
    [InlineData(EvidenceTransitions.Registered)]
    public void SequenceRule_AGenesisOnlyPlacementTransition_IsRefusedAfterSequenceOne(string transition)
    {
        Make(EvidenceStream.Placement, transition: transition, sequence: 1).Sequence.ShouldBe(1);
        foreach (long sequence in new[] { 2L, 3L, long.MaxValue })
        {
            Should.Throw<ArgumentOutOfRangeException>(() => Make(EvidenceStream.Placement, transition: transition, sequence: sequence))
                .ParamName.ShouldBe("Sequence");
        }
    }

    [Theory]
    [InlineData(EvidenceTransitions.Committed)]
    [InlineData(EvidenceTransitions.Retired)]
    [InlineData(EvidenceTransitions.Quarantined)]
    [InlineData(EvidenceTransitions.QuarantineCleared)]
    public void SequenceRule_ALaterPlacementTransition_IsRefusedAtGenesis(string transition)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => Make(EvidenceStream.Placement, transition: transition, sequence: 1))
            .ParamName.ShouldBe("Sequence");
        foreach (long sequence in new[] { 2L, 3L, long.MaxValue })
        {
            Make(EvidenceStream.Placement, transition: transition, sequence: sequence).Sequence.ShouldBe(sequence);
        }
    }

    [Fact]
    public void SequenceRule_ExemptsAssigned_SoAnAssignmentMayMoveToANewEpoch()
    {
        // shard-rebalancing.md moves an assignment to a new epoch on its chain; a decode rule would force format v2. The
        // catalog and the unit rebuild refuse Assigned after genesis instead.
        foreach (long sequence in new[] { 1L, 2L, 9L })
        {
            Make(EvidenceStream.Placement, transition: EvidenceTransitions.Assigned, sequence: sequence).Sequence.ShouldBe(sequence);
        }
    }

    [Fact]
    public void SequenceRule_Administered_IsOnlyAtSequenceTwo_DirectlyAfterItsClaimed()
    {
        Make(EvidenceStream.Ledger, transition: EvidenceTransitions.Administered, sequence: 2).Sequence.ShouldBe(2);
        foreach (long sequence in new[] { 1L, 3L, long.MaxValue })
        {
            Should.Throw<ArgumentOutOfRangeException>(() => Make(EvidenceStream.Ledger, transition: EvidenceTransitions.Administered, sequence: sequence))
                .ParamName.ShouldBe("Sequence");
        }
    }

    [Theory]
    [InlineData(EvidenceTransitions.Claimed)]
    [InlineData(EvidenceTransitions.Dispatched)]
    [InlineData(EvidenceTransitions.Completed)]
    [InlineData(EvidenceTransitions.Unknown)]
    [InlineData(EvidenceTransitions.Resolved)]
    public void SequenceRule_LeavesTheOtherLedgerTransitionsAsTheyWere(string transition)
    {
        foreach (long sequence in new[] { 1L, 2L, 3L, 9L })
        {
            Make(EvidenceStream.Ledger, transition: transition, sequence: sequence).Sequence.ShouldBe(sequence);
        }
    }

    [Theory]
    [InlineData(EvidenceStream.Placement, "Claimed")]
    [InlineData(EvidenceStream.Placement, "Resolved")]
    [InlineData(EvidenceStream.Ledger, "Assigned")]
    [InlineData(EvidenceStream.Ledger, "Reserved")]
    [InlineData(EvidenceStream.Ledger, "Committed")]
    [InlineData(EvidenceStream.Ledger, "Retired")]
    [InlineData(EvidenceStream.Ledger, "Registered")]
    [InlineData(EvidenceStream.Placement, "Administered")]
    [InlineData(EvidenceStream.Placement, "assigned")]
    [InlineData(EvidenceStream.Placement, "")]
    [InlineData(EvidenceStream.Ledger, "Nope")]
    public void Constructor_RejectsATransitionThatIsUnknownForItsStream(EvidenceStream stream, string transition)
    {
        Should.Throw<ArgumentException>(() => Make(stream, transition: transition));
    }

    [Fact]
    public void Constructor_RejectsAnUndefinedStream()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => Make((EvidenceStream)7));
    }

    [Fact]
    public void Constructor_RejectsNulls()
    {
        Should.Throw<ArgumentNullException>(() => new EvidenceDraft(
            EvidenceStream.Placement, null!, "Assigned", Target, Activation, 1, Now, new Dictionary<string, string>()));
        Should.Throw<ArgumentNullException>(() => Make(transition: null!));
        Should.Throw<ArgumentNullException>(() => new EvidenceRecord(Make().Draft, Attempt, null!));
        Should.Throw<ArgumentNullException>(() => new EvidenceRecord(null!, Attempt, Zeroes));
        Should.Throw<ArgumentNullException>(() => new EvidenceDraft(
            EvidenceStream.Placement, Key, "Assigned", null!, Activation, 1, Now, new Dictionary<string, string>()));
        Should.Throw<ArgumentNullException>(() => new EvidenceDraft(
            EvidenceStream.Placement, Key, "Assigned", Target, Activation, 1, Now, null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("abc")]
    [InlineData("AB12")]
    [InlineData("zz")]
    [InlineData("ab 1")]
    [InlineData("ab12\n")]
    [InlineData("ab12")]
    [InlineData("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc")]
    [InlineData("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc")]
    [InlineData("CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC")]
    [InlineData("zccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc")]
    public void Constructor_RequiresA64CharacterLowercaseHexKey(string key)
    {
        Should.Throw<ArgumentException>(() => Make(recordKey: key));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_RequiresAPositiveSequence(long sequence)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => Make(sequence: sequence));
    }

    [Fact]
    public void Constructor_RejectsAnEmptyActivation()
    {
        Should.Throw<ArgumentException>(() => Make(activation: Guid.Empty));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-5)]
    public void Constructor_RequiresAUtcOffsetOfZero(int offsetHours)
    {
        Should.Throw<ArgumentException>(() => Make(utc: new DateTimeOffset(2026, 12, 17, 1, 2, 3, TimeSpan.FromHours(offsetHours))));
    }

    [Fact]
    public void Constructor_RequiresAZeroPredecessorAtTheGenesisAndANonZeroOneAfterward()
    {
        Make(sequence: 1, prevHash: Zeroes).PrevHash.ShouldBe(Zeroes);
        Make(sequence: 2, prevHash: Chained).PrevHash.ShouldBe(Chained);

        Should.Throw<ArgumentException>(() => Make(sequence: 1, prevHash: Chained));
        Should.Throw<ArgumentException>(() => Make(sequence: 2, prevHash: Zeroes));
        Should.Throw<ArgumentException>(() => Make(sequence: long.MaxValue, prevHash: Zeroes));
    }

    [Theory]
    [InlineData("")]
    [InlineData("00")]
    [InlineData("AB00000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("g000000000000000000000000000000000000000000000000000000000000000")]
    public void Constructor_RequiresA64CharacterLowercaseHexPrevHash(string prevHash)
    {
        Should.Throw<ArgumentException>(() => Make(prevHash: prevHash));
        Should.Throw<ArgumentException>(() => Make(prevHash: new string('a', 65)));
    }

    [Fact]
    public void Constructor_CopiesTheFactsSoTheCallerCannotChangeThem()
    {
        var source = new Dictionary<string, string> { ["policy"] = "p1" };
        EvidenceRecord record = Make(facts: source);

        source["policy"] = "changed";
        source["extra"] = "x";

        record.Facts.Count.ShouldBe(1);
        record.Facts["policy"].ShouldBe("p1");
        (record.Facts is IDictionary<string, string> writable && !writable.IsReadOnly).ShouldBeFalse();
    }

    [Fact]
    public void Constructor_CopiesFactsWithOrdinalKeyComparison()
    {
        EvidenceRecord record = Make(facts: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Policy"] = "p1" });

        record.Facts.ContainsKey("Policy").ShouldBeTrue();
        record.Facts.ContainsKey("policy").ShouldBeFalse();
    }

    [Fact]
    public void Constructor_RejectsInvalidFacts()
    {
        Should.Throw<ArgumentException>(() => Make(facts: new Dictionary<string, string> { [""] = "v" }));
        Should.Throw<ArgumentException>(() => Make(facts: new Dictionary<string, string> { ["k"] = null! }));
        Should.Throw<ArgumentException>(() => Make(facts: new Dictionary<string, string> { [new string('k', EvidenceDraft.MaxFactKeyLength + 1)] = "v" }));
        Should.Throw<ArgumentException>(() => Make(facts: new Dictionary<string, string> { ["k"] = new string('v', EvidenceDraft.MaxFactValueLength + 1) }));

        Dictionary<string, string> tooMany = Enumerable.Range(0, EvidenceDraft.MaxFactCount + 1).ToDictionary(i => $"k{i}", _ => "v");
        Should.Throw<ArgumentException>(() => Make(facts: tooMany));
    }

    // The v1 fact character set: printable ASCII without '"' or '\', so the canonical bytes hold each fact unescaped.
    [Theory]
    [InlineData("\"")]
    [InlineData("\\")]
    [InlineData("\u001f")]
    [InlineData("\u007f")]
    [InlineData("\n")]
    [InlineData("\t")]
    [InlineData("\u00e9")]
    [InlineData("\u2028")]
    [InlineData("\ud83d\ude00")]
    public void Constructor_RejectsAFactKeyOrValueOutsideTheCharacterSet(string character)
    {
        Should.Throw<ArgumentException>(() => Make(facts: new Dictionary<string, string> { ["k" + character] = "v" }));
        Should.Throw<ArgumentException>(() => Make(facts: new Dictionary<string, string> { ["k"] = "v" + character }));
    }

    [Fact]
    public void Constructor_AcceptsEveryPrintableAsciiCharacterButQuoteAndBackslash()
    {
        string printable = new([.. Enumerable.Range(0x20, 0x7f - 0x20).Select(c => (char)c).Where(c => c is not '"' and not '\\')]);

        EvidenceRecord record = Make(facts: new Dictionary<string, string> { [printable[..64]] = printable, ["empty"] = string.Empty });

        record.Facts[printable[..64]].ShouldBe(printable);
        record.Facts["empty"].ShouldBeEmpty();
    }

    [Fact]
    public void Constructor_AcceptsFactsAtTheBounds()
    {
        Dictionary<string, string> facts = Enumerable.Range(0, EvidenceDraft.MaxFactCount)
            .ToDictionary(i => i == 0 ? new string('k', EvidenceDraft.MaxFactKeyLength) : $"k{i}", _ => new string('v', EvidenceDraft.MaxFactValueLength));

        Make(facts: facts).Facts.Count.ShouldBe(EvidenceDraft.MaxFactCount);
    }

    [Fact]
    public void Constructor_RejectsFactKeysThatCollideUnderOrdinalComparison()
    {
        // A comparer that never matches lets the caller's map hold two keys with identical text.
        var source = new Dictionary<string, string>(new NeverEqual());
        source.Add("policy", "p1");
        source.Add(new string("policy".AsSpan()), "p2");
        source.Count.ShouldBe(2);

        Should.Throw<ArgumentException>(() => Make(facts: source));
    }

    [Fact]
    public void FactLimits_AreNotPartOfThePublicApi()
    {
        // The record's public constants are its stored size cap and the name of the fact every record carries; the fact
        // limits stay internal to the draft.
        typeof(EvidenceRecord).GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
            .Select(f => f.Name).ShouldBe([nameof(EvidenceRecord.MaxRecordBytes), nameof(EvidenceRecord.UnitBindingFact)]);
        typeof(EvidenceDraft).GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance).ShouldBeEmpty();
    }

    [Fact]
    public void ToString_RevealsNeitherTheKeyNorTheFacts()
    {
        EvidenceRecord record = Make(recordKey: string.Concat(Enumerable.Repeat("deadbeef", 8)), facts: new Dictionary<string, string> { ["secretfact"] = "secretvalue" });

        string text = record.ToString();

        text.ShouldNotContain("deadbeef");
        text.ShouldNotContain("secretfact");
        text.ShouldNotContain("secretvalue");
        text.ShouldContain("Assigned");
    }

    [Fact]
    public void Equality_ComparesFactsByContent()
    {
        EvidenceRecord a = Make(facts: new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        EvidenceRecord same = Make(facts: new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" });
        EvidenceRecord different = Make(facts: new Dictionary<string, string> { ["a"] = "1", ["b"] = "3" });
        EvidenceRecord fewer = Make(facts: new Dictionary<string, string> { ["a"] = "1" });

        a.ShouldBe(same);
        a.GetHashCode().ShouldBe(same.GetHashCode());
        a.ShouldNotBe(different);
        a.ShouldNotBe(fewer);
        a.ShouldNotBe(Make(sequence: 2, facts: new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" }));
    }

    private sealed class NeverEqual : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) => false;

        public int GetHashCode(string obj) => StringComparer.Ordinal.GetHashCode(obj);
    }
}
