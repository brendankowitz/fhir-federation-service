using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Ledger;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The SQL ledger store never stores replay facts unencrypted or encrypts uncounted: without counted replay fact sealing it
/// refuses to start. A stored row that does not verify on read is unavailable, never a caller error.
/// </summary>
public sealed class SqlMutationLedgerTests
{
    private const string Federation = "federation";
    private const string StableCaller = "caller";
    private static readonly HmacPlacementKeyProtector Keys = new(new byte[32], "federation-identity.1");
    private static readonly string Token = new('a', 64);
    private static readonly Guid Admission = Guid.NewGuid();
    private static readonly Target Target = new(ShardAlias.Parse("k7q2"), 3, 7);
    private static readonly QualifiedIdentity Identity = new(Target.ShardAlias, ResourceType.Parse("Patient"), ResourceId.Parse("p1"));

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

    [Theory]
    [InlineData("update", DispatchInteraction.Update)]
    [InlineData("delete", DispatchInteraction.Delete)]
    public void AVerifiedRow_RestoresItsStoredKindAsTheBindingsInteraction(string kind, DispatchInteraction expected)
    {
        (SqlMutationLedger.StoredIntent stored, (string, Guid)[] identities) = Row(kind);

        LedgerRecord record = SqlMutationLedger.Verify(Federation, Keys, PassThrough.Instance, LedgerKey(kind), stored, identities);

        record.Binding.Interaction.ShouldBe(expected);
    }

    // A sealed, authenticated row whose interaction kind no claim admits is inconsistent stored data: the read reports it
    // as the payload-free unavailable failure, not as the ArgumentException a caller's bad input gets.
    [Theory]
    [InlineData("create")]
    [InlineData("transaction")]
    [InlineData("Update")]
    public void ARowWithAKindNoClaimAdmits_IsUnavailable(string kind)
    {
        (SqlMutationLedger.StoredIntent stored, (string, Guid)[] identities) = Row(kind);

        Should.Throw<PlacementUnavailableException>(
            () => SqlMutationLedger.Verify(Federation, Keys, PassThrough.Instance, LedgerKey(kind), stored, identities));
    }

    // A read that returns fewer identity rows than the sealed facts recompute (as a session's SET ROWCOUNT truncates it) is
    // refused as unavailable, never returned as a smaller identity set. Every V1 claim binds one identity, so a truncated
    // read is one that returns none.
    [Fact]
    public void ARowWithFewerIdentityRowsThanItsFacts_IsUnavailable()
    {
        (SqlMutationLedger.StoredIntent stored, _) = Row("update");

        Should.Throw<PlacementUnavailableException>(
            () => SqlMutationLedger.Verify(Federation, Keys, PassThrough.Instance, LedgerKey("update"), stored, []));
    }

    private static string LedgerKey(string kind) => Keys.ProtectLedgerLookup(PlacementFrame.Ledger(Federation, StableCaller, kind, Token));

    // The row a claim of this kind would have stored, sealed for its own L so only the kind can fail verification.
    private static (SqlMutationLedger.StoredIntent Stored, (string, Guid)[] Identities) Row(string kind)
    {
        var facts = new LedgerReplayFacts(
            StableCaller, kind, Token, new string('b', 64), new string('c', 64), new string('d', 64), Admission, [Identity]);
        ReplayFactsEnvelope envelope = facts.Seal(PassThrough.Instance, LedgerKey(kind), Target);
        var stored = new SqlMutationLedger.StoredIntent(
            EvidenceTransitions.Claimed,
            Admission,
            Target.ShardAlias.Value,
            Target.Generation,
            Target.PlacementEpoch,
            envelope.KeyVersion,
            envelope.Ciphertext.ToArray(),
            1);
        return (stored, [(LedgerIntent.OperationIdentityKey(Identity, Keys), Admission)]);
    }

    /// <summary>TEST ONLY. Seals nothing: these tests verify the stored kind, not the AEAD.</summary>
    private sealed class PassThrough : IReplayFactProtector
    {
        public static readonly PassThrough Instance = new();

        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => plaintext.ToArray();

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => sealedFacts.ToArray();
    }
}
