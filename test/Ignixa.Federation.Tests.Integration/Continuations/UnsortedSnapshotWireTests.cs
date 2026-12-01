using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// Pins the exact unsorted v2 bytes the encoder writes, so that sharing payload primitives with other snapshot codecs
/// cannot silently change a payload already issued in a token.
/// </summary>
public sealed class UnsortedSnapshotWireTests
{
    private const int ByteLimit = 4096;

    // Hand-derived from the documented v2 layout. "n" = 6E, "雪" = E9 9B AA, "Patient" = 50617469656E74, "P1" = 5031.
    private const string Patient = "0000000750617469656E74";
    private const string GetA = "0000000161" + Patient + "00000000" + "00" + "00000000";
    private const string Occurrence = "00000001" + "000000016E" + "00000003E99BAA";
    private const string PostB = "0000000162" + Patient + "00000000" + "01" + Occurrence;
    private static readonly ShardId A = ShardId.Parse("a");
    private static readonly ShardId B = ShardId.Parse("b");
    private static readonly ResourceType PatientType = ResourceType.Parse("Patient");
    private static readonly ParameterOccurrence[] Parameters = [new("n", "雪")];
    private static readonly ShardRegistry Registry = ShardRegistry.Create(
        [Shard("a"), Shard("b")],
        [new BackendProfile("Synthetic", true, 50, NextLinkRedemption.RepostToSearch, null)]);

    [Fact]
    public void Encode_AtStart_WritesThePinnedBytes()
    {
        var snapshot = new UnsortedContinuationSnapshot([Get(A)], 1, UnsortedContinuation.AtStart(A));

        Hex(snapshot).ShouldBe("02" + "00000001" + "00000001" + GetA + "00" + "0000000161" + Revision(A));
    }

    [Fact]
    public void Encode_AtSearch_WritesThePinnedBytes()
    {
        var replay = new ShardSearchRequest(B, PatientType, Parameters, 2, ShardSearchMethod.PostSearch);
        var snapshot = new UnsortedContinuationSnapshot(
            [Post(B), Get(A)], 3, UnsortedContinuation.AtSearch(replay, new ResourceKey(B, PatientType, ResourceId.Parse("P1"))));

        Hex(snapshot).ShouldBe(
            "02" + "00000003" + "00000002" + PostB + GetA
            + "01" + "0000000162" + Patient + "00000002" + "01" + Occurrence + "0000000162" + Patient + "000000025031"
            + Revision(A, B));
    }

    [Fact]
    public void Encode_AtCursor_WritesThePinnedBytes()
    {
        var cursor = new ShardCursor(A, PatientType, "?x", NextLinkRedemption.FollowGet);
        var anchor = new ResourceKey(A, PatientType, ResourceId.Parse("P1"));
        var snapshot = new UnsortedContinuationSnapshot(
            [Get(A, Parameters)], 7, UnsortedContinuation.AtCursor(cursor, anchor, new CursorCycleState(0x0123456789ABCDEFUL, 2, 1)));

        Hex(snapshot).ShouldBe(
            "02" + "00000007" + "00000001" + "0000000161" + Patient + "00000000" + "00" + Occurrence
            + "02" + "0000000161" + Patient + "000000023F78" + "00"
            + "01" + "0000000161" + Patient + "000000025031"
            + "01" + "0123456789ABCDEF" + "00000002" + "00000001"
            + Revision(A));
    }

    private static string Hex(UnsortedContinuationSnapshot snapshot)
    {
        var codec = new UnsortedSnapshotCodec(ByteLimit, Registry);
        codec.Encode(snapshot, out byte[]? bytes).ShouldBe(UnsortedSnapshotOutcome.Success);
        codec.Decode(bytes.ShouldNotBeNull(), out _).ShouldBe(UnsortedSnapshotOutcome.Success);
        return Convert.ToHexString(bytes);
    }

    private static string Revision(params ShardId[] shards) => Registry.ComputeVersion(shards).ToUpperInvariant();

    private static ShardSearchRequest Get(ShardId shard, ParameterOccurrence[]? parameters = null) =>
        new(shard, PatientType, parameters ?? [], 0, ShardSearchMethod.Get);

    private static ShardSearchRequest Post(ShardId shard) => new(shard, PatientType, Parameters, 0, ShardSearchMethod.PostSearch);

    private static ShardOptions Shard(string id) => new()
    {
        Id = id,
        Alias = id,
        BaseUrl = $"https://{id}.example.test/fhir",
        Profile = "Synthetic",
        Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example.test" },
    };
}
