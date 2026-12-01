using System.Globalization;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Execution.Sorted;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Continuations.SortedCheckpointText;

namespace Ignixa.Federation.Tests.Integration.Continuations;

public sealed class SortedSnapshotCodecTests
{
    private const int ByteLimit = 4096;

    // Hand-derived instants: ticks (clock time) then offset minutes. Tb is Ta's UTC instant at another offset.
    private const string Ta = "08DF380FA7C0E007" + "0000014A"; // 2026-11-01T12:00:00.0000007+05:30
    private const string Tb = "08DF379E7FE56407" + "FFFFFE20"; // 2026-10-31T22:30:00.0000007-08:00
    private const string Pa = "08DF380FA7284987" + "0000014A"; // Ta - 1s
    private const string Later = "08DF380FA8597687" + "0000014A"; // Ta + 1s
    private const string PatientText = "0000000750617469656E74";
    private const string Occurrence = "00000001" + "000000016E" + "00000003E99BAA"; // n=雪
    private const string GetC = "0000000163" + PatientText + "00000000" + "00" + "00000000";
    private const string PostA = "0000000161" + PatientText + "00000000" + "01" + Occurrence;
    private const string GetB = "0000000162" + PatientText + "00000000" + "00" + "00000000";
    private const string Streams = GetC + PostA + GetB;
    private const string IdX = "0000000178";
    private const string Cycle = "01" + "0123456789ABCDEF" + "00000002" + "00000001";
    private const string OwnerA =
        "02" + "0000000161" + "000000053F63743D31" + "01" + "01" + Ta + IdX + Cycle + "01" + Pa;
    private const string OwnerB = "01" + "0000000162" + "00000002" + "01" + Tb + IdX;
    private const string OwnerC = "03" + "0000000163" + "00";
    private const string Header = "81" + "00" + "00000005" + "00000003";
    private const string Body = Header + Streams + OwnerA + OwnerB + OwnerC;

    // Body without owner a's preceding instant: valid in either direction, so a direction fault is its only fault.
    private const string DirectionNeutral =
        Header + Streams + "02" + "0000000161" + "000000053F63743D31" + "01" + "01" + Ta + IdX + Cycle + "00" + OwnerB + OwnerC;

    private static readonly ShardId A = ShardId.Parse("a");
    private static readonly ShardId B = ShardId.Parse("b");
    private static readonly ShardId C = ShardId.Parse("c");
    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly ParameterOccurrence[] Parameters = [new("n", "雪")];
    private static readonly ShardRegistry Registry = ShardRegistry.Create(
        [Shard("a"), Shard("b"), Shard("c")],
        [new BackendProfile("Synthetic", true, 50, NextLinkRedemption.RepostToSearch, null)]);
    private static readonly string Revision = Registry.ComputeVersion([A, B, C]).ToUpperInvariant();
    private static readonly DateTimeOffset AnchorA = new DateTimeOffset(2026, 11, 1, 12, 0, 0, new TimeSpan(5, 30, 0)).AddTicks(7);
    private static readonly DateTimeOffset AnchorB = AnchorA.ToOffset(TimeSpan.FromHours(-8));

    [Fact]
    public void Encode_TheFixture_WritesTheHandFramedBytes()
    {
        byte[] bytes = Encode(Fixture());

        Convert.ToHexString(bytes).ShouldBe(Body + Revision);
        Describe(Decode(bytes).Continuation).ShouldBe(Describe(Fixture().Continuation));
    }

    [Fact]
    public void Decode_TheHandFramedBytes_RestoresPlannedStreamsAndEveryOwnerField()
    {
        SortedContinuationSnapshot restored = Decode(Convert.FromHexString(Body + Revision));

        restored.Streams.Select(Describe).ShouldBe(
            ["c/Patient Get count 0 ", "a/Patient PostSearch count 0 n=雪", "b/Patient Get count 0 "]);
        Describe(restored.Continuation).ShouldBe(
            "Patient Ascending 5 | "
            + "a: cursor a/Patient ?ct=1 RepostToSearch, after a/Patient/x@2026-11-01T12:00:00.0000007+05:30, "
            + "cycle 0123456789ABCDEF/2/1, preceding 2026-11-01T11:59:59.0000007+05:30 | "
            + "b: search b/Patient Get count 2 , after b/Patient/x@2026-10-31T22:30:00.0000007-08:00, cycle /1/0, no preceding | "
            + "c: end, unanchored, cycle /1/0, no preceding");
    }

    [Fact]
    public void RoundTrip_RestoresTheRemainingOwnerShapes()
    {
        var replay = new ShardSearchRequest(A, Patient, Parameters, 100, ShardSearchMethod.PostSearch);
        var cursor = new ShardCursor(B, Patient, "?ct=α%2b+%FF&empty=", NextLinkRedemption.FollowGet);
        var anchorC = new SortedAnchor(AnchorB.AddDays(-3), new ResourceKey(C, Patient, ResourceId.Parse("y.1")));
        var continuation = new SortedContinuation(
            Patient,
            LastUpdatedSort.Descending,
            100,
            [
                SortedStreamContinuation.AtSearch(replay, null),
                SortedStreamContinuation.AtCursor(cursor, null, CursorCycleState.Initial, null),
                SortedStreamContinuation.AtEnd(C, anchorC),
            ]);
        var original = new SortedContinuationSnapshot([Get(C), Post(A), Get(B)], continuation);

        SortedContinuationSnapshot restored = Decode(Encode(original));

        Describe(restored.Continuation).ShouldBe(Describe(continuation));
        restored.Streams.Select(Describe).ShouldBe(original.Streams.Select(Describe));
    }

    [Fact]
    public void Snapshot_CopiesTheCallersPlan()
    {
        ShardSearchRequest[] plan = [Get(C), Post(A), Get(B)];
        var snapshot = new SortedContinuationSnapshot(plan, Fixture().Continuation);
        plan[0] = plan[2];

        snapshot.Streams.Select(stream => stream.Shard).ShouldBe([C, A, B]);
    }

    [Fact]
    public void Codec_EnforcesTheSameExactByteLimitOnEncodeAndDecode()
    {
        byte[] bytes = Encode(Fixture());
        var exact = new SortedSnapshotCodec(bytes.Length, Registry);
        var tooSmall = new SortedSnapshotCodec(bytes.Length - 1, Registry);

        exact.Encode(Fixture(), out byte[]? exactBytes).ShouldBe(SortedSnapshotOutcome.Success);
        exactBytes.ShouldBe(bytes);
        exact.Decode(bytes, out _).ShouldBe(SortedSnapshotOutcome.Success);
        tooSmall.Encode(Fixture(), out byte[]? failedBytes).ShouldBe(SortedSnapshotOutcome.TooLarge);
        failedBytes.ShouldBeNull();
        tooSmall.Decode(bytes, out SortedContinuationSnapshot? failed).ShouldBe(SortedSnapshotOutcome.TooLarge);
        failed.ShouldBeNull();
    }

    [Fact]
    public void Codec_RequiresAPositiveBudget() =>
        Should.Throw<ArgumentOutOfRangeException>(() => new SortedSnapshotCodec(0, Registry));

    [Theory]
    [InlineData("00", LastUpdatedSort.Ascending)]
    [InlineData("01", LastUpdatedSort.Descending)]
    public void Decode_TheDirectionByte_SelectsTheSortDirection(string direction, LastUpdatedSort expected)
    {
        SortedContinuationSnapshot restored = Decode(Convert.FromHexString("81" + direction + DirectionNeutral[4..] + Revision));

        restored.Continuation.Direction.ShouldBe(expected);
    }

    [Theory]
    [InlineData("00")]
    [InlineData("01")]
    [InlineData("02")]
    [InlineData("03")]
    [InlineData("80")]
    [InlineData("82")]
    [InlineData("FF")]
    public void Decode_AnotherVersionByte_IsUnsupported(string version)
    {
        string hex = version + Body[2..] + Revision;

        new SortedSnapshotCodec(ByteLimit, Registry).Decode(Convert.FromHexString(hex), out SortedContinuationSnapshot? decoded)
            .ShouldBe(SortedSnapshotOutcome.UnsupportedVersion);
        decoded.ShouldBeNull();
    }

    [Fact]
    public void SortedAndUnsortedPayloads_AreNeverAcceptedByTheOtherCodec()
    {
        var unsorted = new UnsortedContinuationSnapshot([Get(A)], 5, UnsortedContinuation.AtStart(A));
        new UnsortedSnapshotCodec(ByteLimit, Registry).Encode(unsorted, out byte[]? unsortedBytes)
            .ShouldBe(UnsortedSnapshotOutcome.Success);
        byte[] sortedBytes = Encode(Fixture());

        new SortedSnapshotCodec(ByteLimit, Registry).Decode(unsortedBytes.ShouldNotBeNull(), out SortedContinuationSnapshot? asSorted)
            .ShouldBe(SortedSnapshotOutcome.UnsupportedVersion);
        asSorted.ShouldBeNull();
        new UnsortedSnapshotCodec(ByteLimit, Registry).Decode(sortedBytes, out UnsortedContinuationSnapshot? asUnsorted)
            .ShouldBe(UnsortedSnapshotOutcome.UnsupportedVersion);
        asUnsorted.ShouldBeNull();
    }

    [Fact]
    public void Decode_EveryProperPrefix_IsInvalid()
    {
        byte[] bytes = Convert.FromHexString(Body + Revision);
        var codec = new SortedSnapshotCodec(ByteLimit, Registry);

        for (int length = 0; length < bytes.Length; length++)
        {
            codec.Decode(bytes.AsSpan(0, length), out SortedContinuationSnapshot? decoded)
                .ShouldBe(SortedSnapshotOutcome.Invalid, "prefix " + length.ToString(CultureInfo.InvariantCulture));
            decoded.ShouldBeNull();
        }
    }

    [Fact]
    public void Decode_AChangedParticipatingRevision_IsGone()
    {
        byte[] bytes = Convert.FromHexString(Body + Revision);
        bytes[^1] ^= 1;

        new SortedSnapshotCodec(ByteLimit, Registry).Decode(bytes, out SortedContinuationSnapshot? decoded)
            .ShouldBe(SortedSnapshotOutcome.Gone);
        decoded.ShouldBeNull();
    }

    [Theory]
    [InlineData("direction 02")]
    [InlineData("direction FF")]
    [InlineData("page size zero")]
    [InlineData("page size above the admitted maximum")]
    [InlineData("negative page size")]
    [InlineData("no streams")]
    [InlineData("negative stream count")]
    [InlineData("huge stream count")]
    [InlineData("one stream too many")]
    [InlineData("one stream too few")]
    [InlineData("owner tag 0")]
    [InlineData("owner tag 4")]
    [InlineData("anchor flag 02")]
    [InlineData("fingerprint flag 02")]
    [InlineData("preceding flag 02")]
    [InlineData("redemption flag 02")]
    [InlineData("method flag 02")]
    [InlineData("overlong UTF-8")]
    [InlineData("encoded surrogate")]
    [InlineData("negative text length")]
    [InlineData("huge text length")]
    [InlineData("huge occurrence count")]
    [InlineData("empty anchor id")]
    [InlineData("owner not planned")]
    [InlineData("repeated owner")]
    [InlineData("owners out of registry order")]
    [InlineData("replay count zero")]
    [InlineData("replay count above the page size")]
    [InlineData("negative replay count")]
    [InlineData("offset beyond fourteen hours")]
    [InlineData("huge offset")]
    [InlineData("negative ticks")]
    [InlineData("maximum ticks")]
    [InlineData("UTC instant out of range")]
    [InlineData("fingerprint absent after a follow")]
    [InlineData("fingerprint present before a follow")]
    [InlineData("steps outside the window")]
    [InlineData("power not a power of two")]
    [InlineData("preceding instant after the anchor")]
    [InlineData("ascending evidence read as descending")]
    [InlineData("preceding instant without an anchor")]
    [InlineData("every owner exhausted")]
    [InlineData("GET stream with a repost cursor")]
    [InlineData("mixed resource types")]
    [InlineData("trailing bytes")]
    public void Decode_MalformedOrContradictoryPayload_IsInvalid(string scenario)
    {
        new SortedSnapshotCodec(ByteLimit, Registry).Decode(Convert.FromHexString(Malformed(scenario)), out SortedContinuationSnapshot? decoded)
            .ShouldBe(SortedSnapshotOutcome.Invalid, scenario);
        decoded.ShouldBeNull();
    }

    [Theory]
    [InlineData("huge stream count")]
    [InlineData("huge text length")]
    [InlineData("huge occurrence count")]
    public void Decode_HostileCounts_AllocateWithinThePayloadsOwnBound(string scenario)
    {
        byte[] bytes = Convert.FromHexString(Malformed(scenario));
        var codec = new SortedSnapshotCodec(ByteLimit, Registry);
        codec.Decode(bytes, out _).ShouldBe(SortedSnapshotOutcome.Invalid);

        long before = GC.GetAllocatedBytesForCurrentThread();
        codec.Decode(bytes, out _).ShouldBe(SortedSnapshotOutcome.Invalid);

        (GC.GetAllocatedBytesForCurrentThread() - before).ShouldBeLessThan(64 * 1024);
    }

    [Theory]
    [InlineData("unregistered shard")]
    [InlineData("owners out of registry order")]
    [InlineData("lone surrogate")]
    public void Encode_UnrepresentableSnapshot_ProducesNoBytes(string scenario)
    {
        SortedContinuationSnapshot snapshot = scenario switch
        {
            "unregistered shard" => Snapshot(
                [Get(ShardId.Parse("d"))],
                SortedStreamContinuation.AtSearch(new(ShardId.Parse("d"), Patient, [], 1, ShardSearchMethod.Get), null)),
            "owners out of registry order" => Snapshot(
                [Get(C), Post(A), Get(B)], Fixture().Continuation.Streams[1], Fixture().Continuation.Streams[0], Fixture().Continuation.Streams[2]),
            "lone surrogate" => Snapshot(
                [Post(A)],
                SortedStreamContinuation.AtCursor(
                    new ShardCursor(A, Patient, "?ct=\uD800", NextLinkRedemption.RepostToSearch), null, CursorCycleState.Initial, null)),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        new SortedSnapshotCodec(ByteLimit, Registry).Encode(snapshot, out byte[]? bytes).ShouldBe(SortedSnapshotOutcome.Invalid);
        bytes.ShouldBeNull();
    }

    [Theory]
    [InlineData("null plan")]
    [InlineData("null continuation")]
    [InlineData("empty plan")]
    [InlineData("null stream")]
    [InlineData("page size above the admitted maximum")]
    [InlineData("stream of another type")]
    [InlineData("more streams than owners")]
    [InlineData("owner without a stream")]
    [InlineData("replay with another method")]
    [InlineData("replay with other parameters")]
    [InlineData("replay with reordered parameters")]
    [InlineData("replay above the page size")]
    [InlineData("GET stream with a repost cursor")]
    public void Snapshot_RejectsAContinuationOfAnotherPlan(string contradiction)
    {
        ParameterOccurrence[] two = [new("n", "雪"), new("m", "雪")];
        ShardSearchRequest[]? plan = [Get(C), Post(A), Get(B)];
        SortedContinuation? continuation = Fixture().Continuation;

        switch (contradiction)
        {
            case "null plan": plan = null; break;
            case "null continuation": continuation = null; break;
            case "empty plan": plan = []; break;
            case "null stream": plan[0] = null!; break;
            case "page size above the admitted maximum": continuation = new(Patient, LastUpdatedSort.Ascending, 101, continuation.Streams); break;
            case "stream of another type": plan[0] = new(C, ResourceType.Parse("Observation"), [], 0, ShardSearchMethod.Get); break;
            case "more streams than owners": plan = [.. plan, Get(ShardId.Parse("d"))]; break;
            case "owner without a stream": plan[1] = Get(ShardId.Parse("d")); break;
            case "replay with another method":
                continuation = WithOwnerB(SortedStreamContinuation.AtSearch(new(B, Patient, [], 2, ShardSearchMethod.PostSearch), null));
                break;
            case "replay with other parameters":
                continuation = WithOwnerB(SortedStreamContinuation.AtSearch(new(B, Patient, Parameters, 2, ShardSearchMethod.Get), null));
                break;
            case "replay with reordered parameters":
                plan[2] = new(B, Patient, two, 0, ShardSearchMethod.Get);
                continuation = WithOwnerB(SortedStreamContinuation.AtSearch(new(B, Patient, [two[1], two[0]], 2, ShardSearchMethod.Get), null));
                break;
            case "replay above the page size":
                continuation = WithOwnerB(SortedStreamContinuation.AtSearch(new(B, Patient, [], 6, ShardSearchMethod.Get), null));
                break;
            case "GET stream with a repost cursor":
                continuation = WithOwnerB(SortedStreamContinuation.AtCursor(
                    new ShardCursor(B, Patient, "?ct=1", NextLinkRedemption.RepostToSearch), null, CursorCycleState.Initial, null));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(contradiction));
        }

        Should.Throw<ArgumentException>(() => new SortedContinuationSnapshot(plan!, continuation!))
            .Message.ShouldNotContain("雪");

        static SortedContinuation WithOwnerB(SortedStreamContinuation owner)
        {
            IReadOnlyList<SortedStreamContinuation> fixture = Fixture().Continuation.Streams;
            return new(Patient, LastUpdatedSort.Ascending, 5, [fixture[0], owner, fixture[2]]);
        }
    }

    /// <summary>
    /// Hand-framed payloads, each one field away from <see cref="Body"/> (or, for the direction faults, from
    /// <see cref="DirectionNeutral"/>), followed by the fixture revision.
    /// </summary>
    private static string Malformed(string scenario)
    {
        const string header = "81" + "00" + "00000005";
        const string owners = OwnerA + OwnerB + OwnerC;
        const string cursorA = "02" + "0000000161" + "000000053F63743D31" + "01";
        string body = scenario switch
        {
            "direction 02" => "81" + "02" + DirectionNeutral[4..],
            "direction FF" => "81" + "FF" + DirectionNeutral[4..],
            "page size zero" => "81" + "00" + "00000000" + Body[12..],
            "page size above the admitted maximum" => "81" + "00" + "00000065" + Body[12..],
            "negative page size" => "81" + "00" + "FFFFFFFF" + Body[12..],
            "no streams" => header + "00000000",
            "negative stream count" => header + "FFFFFFFF" + Streams + owners,
            "huge stream count" => header + "7FFFFFFF" + Streams + owners,
            "one stream too many" => header + "00000004" + Streams + owners,
            "one stream too few" => header + "00000002" + Streams + owners,
            "owner tag 0" => Header + Streams + OwnerA + OwnerB + "00" + OwnerC[2..],
            "owner tag 4" => Header + Streams + OwnerA + OwnerB + "04" + OwnerC[2..],
            "anchor flag 02" => Header + Streams + OwnerA + "01" + "0000000162" + "00000002" + "02" + Tb + IdX + OwnerC,
            "fingerprint flag 02" => Header + Streams + cursorA + "01" + Ta + IdX + "02" + "0123456789ABCDEF" + "00000002" + "00000001" + "01" + Pa + OwnerB + OwnerC,
            "preceding flag 02" => Header + Streams + cursorA + "01" + Ta + IdX + Cycle + "02" + Pa + OwnerB + OwnerC,
            "redemption flag 02" => Header + Streams + "02" + "0000000161" + "000000053F63743D31" + "02" + "01" + Ta + IdX + Cycle + "01" + Pa + OwnerB + OwnerC,
            "method flag 02" => Header + "0000000163" + PatientText + "00000000" + "02" + "00000000" + PostA + GetB + owners,
            "overlong UTF-8" => Header + Streams + OwnerA + OwnerB + "03" + "00000002C1A3" + "00",
            "encoded surrogate" => Header + Streams + OwnerA + OwnerB + "03" + "00000003EDA080" + "00",
            "negative text length" => Header + Streams + OwnerA + OwnerB + "03" + "FFFFFFFF63" + "00",
            "huge text length" => Header + Streams + OwnerA + OwnerB + "03" + "7FFFFFFF63" + "00",
            "huge occurrence count" => Header + GetC + "0000000161" + PatientText + "00000000" + "01" + "7FFFFFFF" + GetB + owners,
            "empty anchor id" => Header + Streams + OwnerA + "01" + "0000000162" + "00000002" + "01" + Tb + "00000000" + OwnerC,
            "owner not planned" => Header + Streams + OwnerA + OwnerB + "03" + "0000000164" + "00",
            "repeated owner" => Header + Streams + OwnerA + OwnerB + OwnerB,
            "owners out of registry order" => Header + Streams + OwnerB + OwnerA + OwnerC,
            "replay count zero" => Header + Streams + OwnerA + "01" + "0000000162" + "00000000" + "01" + Tb + IdX + OwnerC,
            "replay count above the page size" => Header + Streams + OwnerA + "01" + "0000000162" + "00000006" + "01" + Tb + IdX + OwnerC,
            "negative replay count" => Header + Streams + OwnerA + "01" + "0000000162" + "FFFFFFFF" + "01" + Tb + IdX + OwnerC,
            "offset beyond fourteen hours" => AnchorAt("08DF380FA7C0E007" + "00000349"),
            "huge offset" => AnchorAt("08DF380FA7C0E007" + "7FFFFFFF"),
            "negative ticks" => AnchorAt("FFFFFFFFFFFFFFFF" + "00000000"),
            "maximum ticks" => AnchorAt("7FFFFFFFFFFFFFFF" + "00000000"),
            "UTC instant out of range" => AnchorAt("2BCA2875F4373FFF" + "FFFFFFC4"),
            "fingerprint absent after a follow" => Header + Streams + cursorA + "01" + Ta + IdX + "00" + "00000002" + "00000001" + "01" + Pa + OwnerB + OwnerC,
            "fingerprint present before a follow" => Header + Streams + cursorA + "01" + Ta + IdX + "01" + "0123456789ABCDEF" + "00000001" + "00000000" + "01" + Pa + OwnerB + OwnerC,
            "steps outside the window" => Header + Streams + cursorA + "01" + Ta + IdX + "01" + "0123456789ABCDEF" + "00000002" + "00000002" + "01" + Pa + OwnerB + OwnerC,
            "power not a power of two" => Header + Streams + cursorA + "01" + Ta + IdX + "01" + "0123456789ABCDEF" + "00000003" + "00000001" + "01" + Pa + OwnerB + OwnerC,
            "preceding instant after the anchor" => Header + Streams + cursorA + "01" + Ta + IdX + Cycle + "01" + Later + OwnerB + OwnerC,
            "ascending evidence read as descending" => "81" + "01" + Body[4..],
            "preceding instant without an anchor" => Header + Streams + cursorA + "00" + Cycle + "01" + Pa + OwnerB + OwnerC,
            "every owner exhausted" => Header + Streams + "03" + "0000000161" + "00" + "03" + "0000000162" + "00" + OwnerC,
            "GET stream with a repost cursor" => Header + Streams + OwnerA + "02" + "0000000162" + "000000053F63743D31" + "01" + "00" + "00" + "00000001" + "00000000" + "00" + OwnerC,
            "mixed resource types" => Header + GetC + PostA + "0000000162" + "0000000B4F62736572766174696F6E" + "00000000" + "00" + "00000000" + owners,
            "trailing bytes" => Body + "00",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        return body + Revision;

        // The fixture with owner a's anchor instant replaced, leaving its preceding instant valid but now maybe unordered.
        static string AnchorAt(string instant) => Header + Streams + cursorA + "01" + instant + IdX + Cycle + "01" + Pa + OwnerB + OwnerC;
    }

    /// <summary>
    /// The fixture: planned c (GET), a (POST), b (GET); owner a holds a followed repost cursor with every optional field,
    /// owner b replays its search at count 2 after an anchor at the same UTC instant, and owner c is exhausted unanchored.
    /// </summary>
    private static SortedContinuationSnapshot Fixture() => Snapshot(
        [Get(C), Post(A), Get(B)],
        SortedStreamContinuation.AtCursor(
            new ShardCursor(A, Patient, "?ct=1", NextLinkRedemption.RepostToSearch),
            new SortedAnchor(AnchorA, Key(A, "x")),
            new CursorCycleState(0x0123456789ABCDEFUL, 2, 1),
            AnchorA.AddSeconds(-1)),
        SortedStreamContinuation.AtSearch(new ShardSearchRequest(B, Patient, [], 2, ShardSearchMethod.Get), new SortedAnchor(AnchorB, Key(B, "x"))),
        SortedStreamContinuation.AtEnd(C, null));

    private static SortedContinuationSnapshot Snapshot(ShardSearchRequest[] plan, params SortedStreamContinuation[] owners) =>
        new(plan, new SortedContinuation(Patient, LastUpdatedSort.Ascending, 5, owners));

    private static ResourceKey Key(ShardId shard, string id) => new(shard, Patient, ResourceId.Parse(id));

    private static ShardSearchRequest Get(ShardId shard) => new(shard, Patient, [], 0, ShardSearchMethod.Get);

    private static ShardSearchRequest Post(ShardId shard) => new(shard, Patient, Parameters, 0, ShardSearchMethod.PostSearch);

    private static byte[] Encode(SortedContinuationSnapshot snapshot)
    {
        new SortedSnapshotCodec(ByteLimit, Registry).Encode(snapshot, out byte[]? bytes).ShouldBe(SortedSnapshotOutcome.Success);
        return bytes.ShouldNotBeNull();
    }

    private static SortedContinuationSnapshot Decode(byte[] bytes)
    {
        new SortedSnapshotCodec(ByteLimit, Registry).Decode(bytes, out SortedContinuationSnapshot? snapshot).ShouldBe(SortedSnapshotOutcome.Success);
        return snapshot.ShouldNotBeNull();
    }

    private static ShardOptions Shard(string id) => new()
    {
        Id = id,
        Alias = id,
        BaseUrl = $"https://{id}.example.test/fhir",
        Profile = "Synthetic",
        Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example.test" },
    };
}
