using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>The lock timeout is bounded and positive, and a lock failure says which lock and how long it waited.</summary>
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
        error.Message.ShouldContain("1.5 s");
        error.Result.ShouldBe(-1);
    }
}
