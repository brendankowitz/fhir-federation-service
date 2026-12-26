using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The migration connection retries its open only after an error a later open can survive: an unavailable, busy or
/// throttled database, or a network failure. Login, permission and other errors fail at once.
/// </summary>
public sealed class ConnectionOpenerTests
{
    [Theory]
    [InlineData(4060)]
    [InlineData(40197)]
    [InlineData(40501)]
    [InlineData(40613)]
    [InlineData(49918)]
    [InlineData(49919)]
    [InlineData(49920)]
    [InlineData(10928)]
    [InlineData(10929)]
    [InlineData(-2)]
    [InlineData(233)]
    [InlineData(10053)]
    [InlineData(10054)]
    [InlineData(10060)]
    public void UnavailableOrNetworkError_IsTransient(int number)
    {
        ConnectionOpener.IsTransient(number).ShouldBeTrue();
    }

    [Theory]
    [InlineData(18456)]
    [InlineData(229)]
    [InlineData(1222)]
    [InlineData(2627)]
    [InlineData(0)]
    public void LoginPermissionOrStatementError_IsNotTransient(int number)
    {
        ConnectionOpener.IsTransient(number).ShouldBeFalse();
    }
}
