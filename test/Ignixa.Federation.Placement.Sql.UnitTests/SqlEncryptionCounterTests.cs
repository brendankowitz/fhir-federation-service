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
}
