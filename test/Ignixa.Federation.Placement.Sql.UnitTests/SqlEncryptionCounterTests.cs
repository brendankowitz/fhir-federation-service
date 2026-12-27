using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Placement.Sql.Ledger;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>The SQL encryption counter refuses malformed reservations before it connects.</summary>
public sealed class SqlEncryptionCounterTests
{
    private const string ConnectionString = "Server=127.0.0.1,1;Database=placement;User ID=runtime;Password=unused;Connect Timeout=1;";

    [Fact]
    public void AnEmptyConnectionString_IsRefused() =>
        Should.Throw<ArgumentException>(() => new SqlEncryptionCounter(" "));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1, ReplayFactSealing.MaxBlockSize + 1)]
    public async Task AReservationOutsideItsBounds_IsRefusedBeforeConnecting(int keyVersion, int count)
    {
        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => new SqlEncryptionCounter(ConnectionString).ReserveAsync(keyVersion, count, TestContext.Current.CancellationToken));
    }

    // #141: the batch's outcome from its two reads: the UPDATE's OUTPUT row (granted) and the closing read of the
    // database's delayed_durability with the row's count. 0 is DISABLED, 1 ALLOWED, 2 FORCED; null is not visible.
    public static TheoryData<long?, int?, long?, string> Outcomes => new()
    {
        { 16, 0, 16, "Granted 16" },
        { 16, 1, 16, "Granted 16" },

        // Another taker's reservation committed between the UPDATE and the closing read: still this grant.
        { 16, 0, 24, "Granted 16" },

        // The setting turned FORCED between the statements: the granted block counts as used, never handed out, and is
        // refused as durability so it pages.
        { 16, 2, 16, "DurabilityForced 0" },
        { null, 0, null, "Missing 0" },
        { null, 1, ReplayFactSealing.Limit - 4, $"LimitReached {ReplayFactSealing.Limit - 4}" },
        { null, 2, 8, "DurabilityForced 0" },
        { null, 2, null, "DurabilityForced 0" },
    };

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void TheBatchsReads_DecideTheOutcome(long? granted, int? durability, long? current, string expected)
    {
        EncryptionReservation outcome = SqlEncryptionCounter.Outcome(granted, durability, current, count: 8);

        $"{outcome.Status} {outcome.Count}".ShouldBe(expected);
    }

    // Uncertain, so the block counts as used and is never handed out: a grant whose setting is not visible by the closing
    // read, or whose row is missing or lower than the grant there; a refusal with room for the block (the setting changed
    // between the statements); a setting that cannot be read.
    public static TheoryData<long?, int?, long?> Uncertain => new()
    {
        { 16, null, 16 },

        // Contradictions: a grant whose row has vanished, or whose count went down, by the closing read.
        { 16, 0, null },
        { 16, 0, 8 },
        { 16, 3, 16 },
        { null, 0, 8 },
        { null, null, 8 },
        { null, null, null },
    };

    [Theory]
    [MemberData(nameof(Uncertain))]
    public void AnUncertainBatch_IsUnavailable(long? granted, int? durability, long? current) =>
        Should.Throw<Ignixa.Federation.Core.Placement.PlacementUnavailableException>(() => SqlEncryptionCounter.Outcome(granted, durability, current, count: 8));
}
