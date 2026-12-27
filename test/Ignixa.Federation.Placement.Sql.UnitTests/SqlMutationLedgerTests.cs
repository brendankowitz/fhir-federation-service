using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Placement.Sql.Ledger;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The SQL ledger store never stores replay facts unencrypted or encrypts uncounted: without counted replay fact sealing it
/// refuses to start.
/// </summary>
public sealed class SqlMutationLedgerTests
{
    private static readonly HmacPlacementKeyProtector Keys = new(new byte[32], "federation-identity.1");

    [Fact]
    public void WithoutCountedReplayFactSealing_TheStoreRefusesToStart()
    {
        InvalidOperationException error = Should.Throw<InvalidOperationException>(
            () => new SqlMutationLedger("Server=unused;Database=unused", "federation", Keys, sealing: null));

        error.Message.ShouldBe(SqlMutationLedger.NoReplayFactSealing);
    }

    [Fact]
    public void WithoutAConnectionStringOrFederation_TheStoreRefusesToStart()
    {
        Should.Throw<ArgumentException>(() => new SqlMutationLedger(" ", "federation", Keys, sealing: null));
        Should.Throw<ArgumentException>(() => new SqlMutationLedger("Server=unused", string.Empty, Keys, sealing: null));
    }
}
