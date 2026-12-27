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
            () => new SqlMutationLedger("Server=unused;Database=unused", "federation", Keys, sealing: null, Evidence));

        error.Message.ShouldBe(SqlMutationLedger.NoReplayFactSealing);
    }

    [Fact]
    public void WithoutAConnectionStringOrFederation_TheStoreRefusesToStart()
    {
        Should.Throw<ArgumentException>(() => new SqlMutationLedger(" ", "federation", Keys, sealing: null, Evidence));
        Should.Throw<ArgumentException>(() => new SqlMutationLedger("Server=unused", string.Empty, Keys, sealing: null, Evidence));
    }

    // #118: a read opens the claim facts from their evidence, so the store needs the evidence store its units write to.
    [Fact]
    public void WithoutAnEvidenceStore_TheStoreRefusesToStart()
    {
        var sealing = new ReplayFactSealing(new NoProtector(), new NoCounter());

        Should.Throw<ArgumentNullException>(() => new SqlMutationLedger("Server=unused;Database=unused", "federation", Keys, sealing, evidence: null!));
    }

    private static readonly IEvidenceWriter Evidence = new NoEvidence();

    // Construction never touches these.
    private sealed class NoEvidence : IEvidenceWriter
    {
        public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class NoProtector : IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => throw new NotSupportedException();

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) => throw new NotSupportedException();
    }

    private sealed class NoCounter : IEncryptionCounter
    {
        public Task<EncryptionReservation> ReserveAsync(int keyVersion, int count, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("update", DispatchInteraction.Update)]
    [InlineData("delete", DispatchInteraction.Delete)]
    public void AVerifiedRow_RestoresItsStoredKindAsTheBindingsInteraction(string kind, DispatchInteraction expected)
    {
        (SqlMutationLedger.StoredIntent stored, (string, Guid)[] identities) = Row(kind);

        LedgerRecord record = Verify(kind, stored, identities);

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
            () => Verify(kind, stored, identities));
    }

    // A read that returns fewer identity rows than the sealed facts recompute (as a session's SET ROWCOUNT truncates it) is
    // refused as unavailable, never returned as a smaller identity set. Every V1 claim binds one identity, so a truncated
    // read is one that returns none.
    [Fact]
    public void ARowWithFewerIdentityRowsThanItsFacts_IsUnavailable()
    {
        (SqlMutationLedger.StoredIntent stored, _) = Row("update");

        Should.Throw<PlacementUnavailableException>(
            () => Verify("update", stored, []));
    }

    private static string LedgerKey(string kind) => Keys.ProtectLedgerLookup(PlacementFrame.Ledger(Federation, StableCaller, kind, Token));

    // The row a claim of this kind would have stored, sealed for its own L so only the kind can fail verification.
    private static (SqlMutationLedger.StoredIntent Stored, (string, Guid)[] Identities) Row(string kind)
    {
        var facts = new LedgerReplayFacts(
            StableCaller, kind, Token, new string('b', 64), new string('c', 64), new string('d', 64), Admission, [Identity], new string('e', 64));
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

    // Opens the row and restores it with the claim facts a claim of this kind would have sealed: one entry, its identity
    // on the row's target, so only the kind or the identity rows can fail verification.
    private static LedgerRecord Verify(string kind, SqlMutationLedger.StoredIntent stored, (string, Guid)[] identities)
    {
        (LedgerReplayFacts facts, Target target) = SqlMutationLedger.Open(PassThrough.Instance, LedgerKey(kind), stored, identities);
        var claimFacts = new ClaimFacts(Admission, kind, [new IdentityMapEntry(0, 0, Identity)], [new ClaimTarget(0, Target)], [ClaimExpectation.None(0)]);
        return SqlMutationLedger.Verify(Federation, Keys, LedgerKey(kind), stored, facts, target, claimFacts, identities);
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
