using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// An <c>sp_getapplock</c> result is read null-safe (#118 follow-up, Copilot Ja9p3): only an int is a result. A null, a
/// DBNull or any other value is no result, which every caller refuses (503), never reads as 0 (acquired).
/// </summary>
public sealed class AppLockResultTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(-3)]
    public void AnIntResult_IsReadAsIs(int result) => AppLockResult.Read(result).ShouldBe(result);

    [Fact]
    public void NoResult_IsNeverAResultCode()
    {
        AppLockResult.Read(null).ShouldBeNull();
        AppLockResult.Read(DBNull.Value).ShouldBeNull();
        AppLockResult.Read(0L).ShouldBeNull();
        AppLockResult.Read("0").ShouldBeNull();
    }
}
