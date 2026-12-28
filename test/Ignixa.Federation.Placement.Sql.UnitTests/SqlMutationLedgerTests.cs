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

    // #151 (Copilot JaJMV): Command Timeout=0 is an infinite wait, so a locking replay read could hang for good behind a claim
    // in flight; the store refuses it at construction. A positive timeout, or none (the default), is accepted.
    [Fact]
    public void WithAnInfiniteCommandTimeout_TheStoreRefusesToStart()
    {
        var sealing = new ReplayFactSealing(new NoProtector(), new NoCounter());

        ArgumentException error = Should.Throw<ArgumentException>(
            () => new SqlMutationLedger("Server=unused;Database=unused;Command Timeout=0", "federation", Keys, sealing, Evidence));
        error.ParamName.ShouldBe("connectionString");
        _ = new SqlMutationLedger("Server=unused;Database=unused;Command Timeout=5", "federation", Keys, sealing, Evidence);
        _ = new SqlMutationLedger("Server=unused;Database=unused", "federation", Keys, sealing, Evidence);
    }

    // #118 follow-up (Ja9p3): the read's lock timeout is checked against the same bound.
    [Theory]
    [InlineData(0L)]
    [InlineData(6_000_000_001L)]
    [InlineData(long.MaxValue)]
    public void ALockTimeoutOutsideTheBound_IsRefused(long ticks)
    {
        var sealing = new ReplayFactSealing(new NoProtector(), new NoCounter());

        Should.Throw<ArgumentOutOfRangeException>(
            () => new SqlMutationLedger("Server=unused;Database=unused", "federation", Keys, sealing, Evidence, lockTimeout: TimeSpan.FromTicks(ticks)))
            .ParamName.ShouldBe("lockTimeout");
    }

    // #151 (Copilot JagkD): an evidence timeout outside the placement timeout bound (above zero, at most ten minutes) is
    // refused at construction, never when a read first uses it, where TimeSpan.MaxValue would escape as
    // ArgumentOutOfRangeException instead of the 503.
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(6_000_000_001L)]
    [InlineData(long.MaxValue)]
    public void AnEvidenceTimeoutOutsideTheBound_IsRefused(long ticks)
    {
        var sealing = new ReplayFactSealing(new NoProtector(), new NoCounter());

        Should.Throw<ArgumentOutOfRangeException>(
            () => new SqlMutationLedger("Server=unused;Database=unused", "federation", Keys, sealing, Evidence, TimeSpan.FromTicks(ticks)))
            .ParamName.ShouldBe("evidenceTimeout");
        _ = new SqlMutationLedger("Server=unused;Database=unused", "federation", Keys, sealing, Evidence, PlacementTimeouts.Max);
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

    // #151: a replay's evidence read is bounded whatever the store's task does once it has returned it: one that never
    // answers and one that cancels itself are both 503 at the bound, never a hang or a TaskCanceledException.
    [Fact]
    public async Task AnEvidenceReadThatNeverAnswers_Is503AtTheBound()
    {
        var never = new TaskCompletionSource<int>();

        await Should.ThrowAsync<PlacementUnavailableException>(
            () => SqlMutationLedger.ReadEvidenceBoundedAsync(_ => never.Task, TimeSpan.FromMilliseconds(100), Ct).WaitAsync(Long, Ct));
    }

    [Fact]
    public async Task AnEvidenceReadThatCancelsItself_Is503()
    {
        await Should.ThrowAsync<PlacementUnavailableException>(
            () => SqlMutationLedger.ReadEvidenceBoundedAsync(_ => Task.FromCanceled<int>(new CancellationToken(canceled: true)), Long, Ct));
    }

    // Only the caller's own cancellation is cancellation.
    [Fact]
    public async Task AnEvidenceReadTheCallerCancels_IsCancellation()
    {
        using var caller = new CancellationTokenSource();
        var never = new TaskCompletionSource<int>();
        Task<int> read = SqlMutationLedger.ReadEvidenceBoundedAsync(_ => never.Task, Long, caller.Token);
        await caller.CancelAsync();

        Exception error = await Should.ThrowAsync<Exception>(() => read.WaitAsync(Long, Ct));
        error.ShouldBeAssignableTo<OperationCanceledException>();
    }

    // #151: a read abandoned at the bound that faults afterwards is still observed, so its fault never surfaces as an
    // UnobservedTaskException once the task is collected.
    [Fact]
    public async Task AnEvidenceReadThatFaultsAfterTheBound_LeavesNoUnobservedException()
    {
        string marker = Guid.NewGuid().ToString("N");
        int unobserved = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(inner => inner.Message == marker))
            {
                Interlocked.Increment(ref unobserved);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await AbandonALateFaultingReadAsync(marker);

            // The abandoned read's continuations can resume this method inline, under the helper's frame; yield first, so
            // nothing on the stack keeps the faulted read alive for the collection.
            await Task.Yield();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        unobserved.ShouldBe(0);
    }

    // In its own method, so nothing on the test's stack keeps the abandoned read alive for the collection above.
    private static async Task AbandonALateFaultingReadAsync(string marker)
    {
        var late = new TaskCompletionSource<int>();
        await Should.ThrowAsync<PlacementUnavailableException>(
            () => SqlMutationLedger.ReadEvidenceBoundedAsync(_ => late.Task, TimeSpan.FromMilliseconds(50), Ct));
        late.SetException(new InvalidOperationException(marker));
    }

    // #151 (Copilot JaJL1): before a read returns a record, the Claimed record's admission, fingerprint, caller scope, grant
    // digest, interaction kind and target, and the ClaimFacts record's target, must equal the opened replay facts and the SQL
    // row. Each differing field alone is 503; the agreeing pair passes.
    public static TheoryData<string> ClaimRecordDisagreements =>
        ["admission", "fingerprint", "caller scope", "grant digest", "interaction kind", "Claimed target", "ClaimFacts target"];

    [Theory]
    [MemberData(nameof(ClaimRecordDisagreements))]
    public void AClaimRecordDisagreeingWithTheFactsOrTheRow_Is503(string field)
    {
        (SqlMutationLedger.StoredIntent stored, LedgerReplayFacts facts, EvidenceRecord claimed, EvidenceRecord envelope) = AgreeingClaim();
        SqlMutationLedger.Agree(claimed, envelope, stored, facts, Target).ShouldBe(envelope.Payload);
        var otherTarget = new Target(Target.ShardAlias, Target.Generation + 1, Target.PlacementEpoch);

        (claimed, envelope) = field switch
        {
            "admission" => (WithClaimedFact(claimed, "admissionId", Guid.NewGuid().ToString("D")), envelope),
            "fingerprint" => (WithClaimedFact(claimed, "fingerprint", new string('f', 64)), envelope),
            "caller scope" => (WithClaimedFact(claimed, "callerScopeHash", new string('f', 64)), envelope),
            "grant digest" => (WithClaimedFact(claimed, "grantDigest", new string('f', 64)), envelope),
            "interaction kind" => (WithClaimedFact(claimed, "interactionKind", "delete"), envelope),
            "Claimed target" => (OnTarget(claimed, otherTarget), envelope),
            "ClaimFacts target" => (claimed, OnTarget(envelope, otherTarget)),
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
        };

        Should.Throw<PlacementUnavailableException>(() => SqlMutationLedger.Agree(claimed, envelope, stored, facts, Target));
    }

    // A Claimed record without one of the facts it must carry is 503, never read as agreeing.
    [Theory]
    [InlineData("admissionId")]
    [InlineData("fingerprint")]
    [InlineData("callerScopeHash")]
    [InlineData("grantDigest")]
    [InlineData("interactionKind")]
    public void AClaimedRecordMissingAFact_Is503(string name)
    {
        (SqlMutationLedger.StoredIntent stored, LedgerReplayFacts facts, EvidenceRecord claimed, EvidenceRecord envelope) = AgreeingClaim();
        var without = new Dictionary<string, string>(claimed.Facts, StringComparer.Ordinal);
        without.Remove(name);
        EvidenceRecord missing = Record(claimed.Transition, claimed.RecordKey, claimed.Target, without, claimed.Payload);

        Should.Throw<PlacementUnavailableException>(() => SqlMutationLedger.Agree(missing, envelope, stored, facts, Target));
    }

    // An update claim's two records as a claim writes them, agreeing with its sealed replay facts and its SQL row.
    private static (SqlMutationLedger.StoredIntent Stored, LedgerReplayFacts Facts, EvidenceRecord Claimed, EvidenceRecord ClaimFacts) AgreeingClaim()
    {
        ProtectedPayload payload = ProtectedPayload.Seal(PassThrough.Instance, 1, "claim facts"u8, "associated data"u8);
        string claimFactsHash = payload.ComputeCiphertextHash();
        var facts = new LedgerReplayFacts(
            StableCaller, "update", Token, new string('b', 64), new string('c', 64), new string('d', 64), Admission, [Identity], claimFactsHash);
        (SqlMutationLedger.StoredIntent stored, _) = Row("update");
        var claimedFacts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["admissionId"] = Admission.ToString("D"),
            ["fingerprint"] = facts.Fingerprint,
            ["callerScopeHash"] = facts.CallerScopeHash,
            ["grantDigest"] = facts.GrantDigest,
            ["interactionKind"] = facts.InteractionKind,
            ["claimFactsHash"] = claimFactsHash,
        };
        return (
            stored,
            facts,
            Record(EvidenceTransitions.Claimed, new string('1', 64), Target, claimedFacts, payload: null),
            Record(EvidenceTransitions.ClaimFacts, new string('2', 64), Target, new Dictionary<string, string>(StringComparer.Ordinal), payload));
    }

    private static readonly Guid ClaimAttempt = Guid.NewGuid();

    private static EvidenceRecord Record(string transition, string recordKey, Target target, IReadOnlyDictionary<string, string> facts, ProtectedPayload? payload) =>
        new(new EvidenceDraft(EvidenceStream.Ledger, recordKey, transition, target, ClaimAttempt, 1, DateTimeOffset.UnixEpoch, facts, payload), ClaimAttempt, new string('0', 64));

    private static EvidenceRecord WithClaimedFact(EvidenceRecord record, string name, string value) =>
        Record(record.Transition, record.RecordKey, record.Target, new Dictionary<string, string>(record.Facts, StringComparer.Ordinal) { [name] = value }, record.Payload);

    private static EvidenceRecord OnTarget(EvidenceRecord record, Target target) =>
        Record(record.Transition, record.RecordKey, target, record.Facts, record.Payload);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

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
