using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The applock and statement lock timeouts are bounded and positive, and a lock failure says which lock, how long it
/// waited and why sp_getapplock refused.
/// </summary>
public sealed class PlacementMigrationOptionsTests
{
    [Fact]
    public void LockTimeout_DefaultsToSixtySeconds()
    {
        new PlacementMigrationOptions().LockTimeout.ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void LockTimeout_BelowOneMillisecond_IsRefused(int milliseconds)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PlacementMigrationOptions { LockTimeout = TimeSpan.FromMilliseconds(milliseconds) });
    }

    [Fact]
    public void LockTimeout_BeyondTheApplockRange_IsRefused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PlacementMigrationOptions { LockTimeout = TimeSpan.FromDays(30) });
    }

    [Fact]
    public void LockFailure_NamesTheLockAndTheTimeout()
    {
        var error = new PlacementMigrationLockException(PlacementSchema.LockResource, TimeSpan.FromMilliseconds(1500), -1);

        error.Message.ShouldContain("'Ignixa.Federation/migrate'");
        error.Message.ShouldContain("within the 1.5 s timeout");
        error.Message.ShouldContain("another migrator held it");
        error.Result.ShouldBe(-1);
    }

    [Theory]
    [InlineData(-2, "cancelled")]
    [InlineData(-3, "deadlock victim")]
    [InlineData(-999, "parameter validation")]
    public void LockFailure_SaysWhySpGetapplockRefused(int result, string reason)
    {
        var error = new PlacementMigrationLockException(PlacementSchema.LockResource, TimeSpan.FromMilliseconds(2500), result);

        error.Message.ShouldContain("'Ignixa.Federation/migrate'");
        error.Message.ShouldContain("within the 2.5 s timeout");
        error.Message.ShouldContain(reason);
        error.Message.ShouldContain($"returned {result}");
        error.Message.ShouldNotContain("another migrator");
        error.Message.ShouldEndWith("Nothing was read or changed.");
    }

    [Fact]
    public void StatementLockTimeout_DefaultsToSixtySeconds()
    {
        new PlacementMigrationOptions().StatementLockTimeout.ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void StatementLockTimeout_BelowOneMillisecond_IsRefused(int milliseconds)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PlacementMigrationOptions { StatementLockTimeout = TimeSpan.FromMilliseconds(milliseconds) });
    }

    [Fact]
    public void StatementLockTimeout_BeyondTheLockTimeoutRange_IsRefused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new PlacementMigrationOptions { StatementLockTimeout = TimeSpan.FromDays(30) });
    }

    [Theory]
    [InlineData(1.0, 1)]
    [InlineData(1.2, 2)]
    [InlineData(1500.0, 1500)]
    public void Milliseconds_RoundsUp(double milliseconds, int expected)
    {
        PlacementMigrationOptions.Milliseconds(TimeSpan.FromMilliseconds(milliseconds)).ShouldBe(expected);
    }
}
