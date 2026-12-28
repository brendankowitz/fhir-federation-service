using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Ledger;
using Ignixa.Federation.Placement.Sql.Units;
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
            () => new SqlMutationLedger(Units, "federation", Keys, sealing: null, Evidence));

        error.Message.ShouldBe(SqlMutationLedger.NoReplayFactSealing);
    }

    [Fact]
    public void WithoutUnitsOrAFederation_TheStoreRefusesToStart()
    {
        Should.Throw<ArgumentNullException>(() => new SqlMutationLedger(null!, "federation", Keys, sealing: null, Evidence));
        Should.Throw<ArgumentException>(() => new SqlMutationLedger(Units, string.Empty, Keys, sealing: null, Evidence));
    }

    // #118: a read opens the claim facts from their evidence, so the store needs the evidence store its units write to.
    [Fact]
    public void WithoutAnEvidenceStore_TheStoreRefusesToStart()
    {
        var sealing = new ReplayFactSealing(new NoProtector(), new NoCounter());

        Should.Throw<ArgumentNullException>(() => new SqlMutationLedger(Units, "federation", Keys, sealing, evidence: null!));
    }

    // #118 follow-up: the ledger reads through its units' open-and-fence path and claims in their units, so its key
    // protector must be of the units' key lineage, or it would derive locks and record keys no unit of them holds.
    [Fact]
    public void AKeyProtectorOfAnotherLineage_IsRefused()
    {
        var sealing = new ReplayFactSealing(new NoProtector(), new NoCounter());
        var other = new HmacPlacementKeyProtector(new byte[32], "another-lineage.1");

        Should.Throw<ArgumentException>(() => new SqlMutationLedger(Units, "federation", other, sealing, Evidence)).ParamName.ShouldBe("keys");
    }

    // #151: an evidence timeout outside the placement timeout bound (above zero, at most ten minutes) is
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
            () => new SqlMutationLedger(Units, "federation", Keys, sealing, Evidence, TimeSpan.FromTicks(ticks)))
            .ParamName.ShouldBe("evidenceTimeout");
        _ = new SqlMutationLedger(Units, "federation", Keys, sealing, Evidence, PlacementTimeouts.Max);
    }

    private static readonly IEvidenceWriter Evidence = new NoEvidence();

    // Units that never connect: construction and the static checks touch no database.
    private static SqlPlacementUnits Units => new("Server=unused;Database=unused", "unused", Guid.NewGuid(), Keys.KeyId, TimeSpan.FromSeconds(5), Evidence);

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
    [InlineData("create", DispatchInteraction.Create)]
    public void AVerifiedRow_RestoresItsStoredKindAsTheBindingsInteraction(string kind, DispatchInteraction expected)
    {
        (SqlMutationLedger.StoredIntent stored, (string, Guid)[] identities) = Row(kind);

        LedgerRecord record = Verify(kind, stored, identities);

        record.Binding.Interaction.ShouldBe(expected);

        // A create's frozen sentinel map comes back from its sealed CreatePair; an update or delete binds none.
        KeyValuePair<QualifiedIdentity, SentinelId>[] sentinels = kind == "create" ? [new(Identity, CreateSentinel)] : [];
        record.Binding.Sentinels.ToArray().ShouldBe(sentinels);
    }

    // A sealed, authenticated row whose interaction kind no claim admits is inconsistent stored data: the read reports it
    // as the payload-free unavailable failure, not as the ArgumentException a caller's bad input gets.
    [Theory]
    [InlineData("transaction")]
    [InlineData("Create")]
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

    // #161: a store that fails with the payload-free 503 after the caller has cancelled still surfaces as the caller's
    // cancellation: the caller's token is checked before any failure is mapped, the store's own 503 included.
    [Fact]
    public async Task AnEvidenceReadThatFailsUnavailable_AfterTheCallerCancelled_IsCancellation()
    {
        using var caller = new CancellationTokenSource();

        // The store's task is already faulted with the 503 when it returns, so the bound's wait sees that failure, not the
        // cancelled token.
        Exception error = await Should.ThrowAsync<Exception>(() => SqlMutationLedger.ReadEvidenceBoundedAsync(
            _ =>
            {
#pragma warning disable CA1849 // Cancelled synchronously, inside the store call, so the task it returns is already faulted.
                caller.Cancel();
#pragma warning restore CA1849
                return Task.FromException<int>(new PlacementUnavailableException());
            },
            Long,
            caller.Token).WaitAsync(Long, Ct));
        error.ShouldBeAssignableTo<OperationCanceledException>();
    }

    // Without the caller's cancellation, the store's own 503 passes through unchanged, the same instance.
    [Fact]
    public async Task AnEvidenceReadThatFailsUnavailable_PassesThroughUnchanged()
    {
        var unavailable = new PlacementUnavailableException();

        (await Should.ThrowAsync<PlacementUnavailableException>(
            () => SqlMutationLedger.ReadEvidenceBoundedAsync<int>(_ => Task.FromException<int>(unavailable), Long, Ct)))
            .ShouldBeSameAs(unavailable);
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

    // #151: before a read returns a record, the Claimed record's admission, fingerprint, caller scope, grant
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

    // #152, design §4: a read opens the claim facts under associated data rebuilt from the ClaimFacts record (its record key
    // and activation) and the row's admission, and requires the image they carry to be the row's replay facts in every
    // field but the claim-facts hash. A claim sealed with the row's image opens to the claim.
    [Fact]
    public void ClaimFactsSealedWithTheRowsImage_OpenToTheClaim()
    {
        ClaimFacts claim = UpdateClaim();
        (EvidenceRecord envelope, LedgerReplayFacts facts) = SealedClaim(claim, ReplayImage());

        ClaimFacts opened = SqlMutationLedger.OpenClaimFacts(BindingProtector.Instance, envelope, envelope.Payload!, facts);

        opened.AdmissionId.ShouldBe(claim.AdmissionId);
        opened.InteractionKind.ShouldBe(claim.InteractionKind);
        opened.IdentityMap.ShouldBe(claim.IdentityMap);
        opened.Targets.ShouldBe(claim.Targets);
        opened.Expectations.ShouldBe(claim.Expectations);
    }

    // An image that differs from the row's replay facts in any field but the claim-facts hash is 503, though the AEAD
    // opens: the read would otherwise restore claim facts sealed for another claim's facts.
    public static TheoryData<string> ImageDisagreements => ["stable caller", "fingerprint", "caller scope", "grant digest", "token"];

    [Theory]
    [MemberData(nameof(ImageDisagreements))]
    public void ClaimFactsWhoseImageIsNotTheRowsFacts_Are503(string field)
    {
        ClaimFacts claim = UpdateClaim();
        (EvidenceRecord envelope, LedgerReplayFacts sealedFacts) = SealedClaim(claim, ReplayImage());
        LedgerReplayFacts other = field switch
        {
            "stable caller" => ReplayImage(stableCaller: "another caller"),
            "fingerprint" => ReplayImage(fingerprint: new string('f', 64)),
            "caller scope" => ReplayImage(callerScopeHash: new string('f', 64)),
            "grant digest" => ReplayImage(grantDigest: new string('f', 64)),
            "token" => ReplayImage(token: new string('9', 64)),
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
        };
        LedgerReplayFacts rowFacts = other.WithClaimFactsHash(sealedFacts.ClaimFactsHash!);

        Should.Throw<PlacementUnavailableException>(() => SqlMutationLedger.OpenClaimFacts(BindingProtector.Instance, envelope, envelope.Payload!, rowFacts));
    }

    // The associated data comes from the ClaimFacts record that carries the payload: the same payload under another record
    // key or activation does not open, and is 503.
    [Theory]
    [InlineData("record key")]
    [InlineData("activation")]
    public void ClaimFactsOpenedUnderAnotherRecordsBinding_Are503(string field)
    {
        (EvidenceRecord envelope, LedgerReplayFacts facts) = SealedClaim(UpdateClaim(), ReplayImage());
        EvidenceRecord moved = field == "record key"
            ? ClaimFactsRecord(new string('3', 64), envelope.ActivationId, envelope.Payload!)
            : ClaimFactsRecord(envelope.RecordKey, Guid.NewGuid(), envelope.Payload!);

        Should.Throw<PlacementUnavailableException>(() => SqlMutationLedger.OpenClaimFacts(BindingProtector.Instance, moved, moved.Payload!, facts));
    }

    private static readonly Guid ClaimActivation = Guid.NewGuid();

    private static ClaimFacts UpdateClaim() =>
        new(Admission, "update", [new IdentityMapEntry(0, 0, Identity)], [new ClaimTarget(0, Target)], [ClaimExpectation.None(0)], []);

    // The row's replay facts as a claim's image: no claim-facts hash.
    private static LedgerReplayFacts ReplayImage(
        string? stableCaller = null, string? fingerprint = null, string? callerScopeHash = null, string? grantDigest = null, string? token = null) =>
        new(
            stableCaller ?? StableCaller,
            "update",
            token ?? Token,
            fingerprint ?? new string('b', 64),
            callerScopeHash ?? new string('c', 64),
            grantDigest ?? new string('d', 64),
            Admission,
            [Identity],
            claimFactsHash: null);

    // A claim's ClaimFacts record, sealed with the given image, and the replay facts the claim stores: the image with the
    // hash of the sealed payload.
    private static (EvidenceRecord Envelope, LedgerReplayFacts Facts) SealedClaim(ClaimFacts claim, LedgerReplayFacts image)
    {
        string recordKey = new('2', 64);
        ProtectedPayload payload = claim.Seal(BindingProtector.Instance, recordKey, ClaimActivation, image);
        return (ClaimFactsRecord(recordKey, ClaimActivation, payload), image.WithClaimFactsHash(payload.ComputePayloadHash()));
    }

    private static EvidenceRecord ClaimFactsRecord(string recordKey, Guid activation, ProtectedPayload payload) =>
        new(
            new EvidenceDraft(
                EvidenceStream.Ledger,
                recordKey,
                EvidenceTransitions.ClaimFacts,
                Target,
                activation,
                1,
                DateTimeOffset.UnixEpoch,
                new Dictionary<string, string>(StringComparer.Ordinal),
                payload),
            ClaimAttempt,
            new string('0', 64));

    // An update claim's two records as a claim writes them, agreeing with its sealed replay facts and its SQL row.
    private static (SqlMutationLedger.StoredIntent Stored, LedgerReplayFacts Facts, EvidenceRecord Claimed, EvidenceRecord ClaimFacts) AgreeingClaim()
    {
        ProtectedPayload payload = ProtectedPayload.Seal(PassThrough.Instance, 1, "claim facts"u8, "associated data"u8);
        string claimFactsHash = payload.ComputePayloadHash();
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
    // on the row's target, so only the kind or the identity rows can fail verification. A create's entry expects its
    // resource absent and carries the one CreatePair naming it.
    private static LedgerRecord Verify(string kind, SqlMutationLedger.StoredIntent stored, (string, Guid)[] identities)
    {
        (LedgerReplayFacts facts, Target target) = SqlMutationLedger.Open(PassThrough.Instance, LedgerKey(kind), stored, identities);
        bool create = kind == "create";
        var claimFacts = new ClaimFacts(
            Admission,
            kind,
            [new IdentityMapEntry(0, 0, Identity)],
            [new ClaimTarget(0, Target)],
            [create ? ClaimExpectation.Absent(0) : ClaimExpectation.None(0)],
            create ? [new CreateFact(0, CreateSentinel, PlacementKey.CreateResource(PlacementScope.Parse("fixture"), Identity.Type, Identity.Id))] : []);
        return SqlMutationLedger.Verify(Federation, Keys, LedgerKey(kind), stored, facts, target, claimFacts, identities);
    }

    private static readonly SentinelId CreateSentinel = SentinelId.New();

    /// <summary>
    /// TEST ONLY. Encrypts nothing, but binds the associated data: the sealed bytes are the associated data's length, the
    /// associated data and the plaintext, and opening under any other associated data fails as an AEAD would.
    /// </summary>
    private sealed class BindingProtector : IReplayFactProtector
    {
        public static readonly BindingProtector Instance = new();

        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
        {
            var sealedBytes = new byte[4 + associatedData.Length + plaintext.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(sealedBytes, associatedData.Length);
            associatedData.CopyTo(sealedBytes.AsSpan(4));
            plaintext.CopyTo(sealedBytes.AsSpan(4 + associatedData.Length));
            return sealedBytes;
        }

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData)
        {
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(sealedFacts);
            return length == associatedData.Length && sealedFacts.Slice(4, length).SequenceEqual(associatedData)
                ? sealedFacts[(4 + length)..].ToArray()
                : throw new System.Security.Cryptography.CryptographicException();
        }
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
