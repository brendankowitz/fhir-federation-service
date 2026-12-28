using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>
/// A test-only durable evidence store: one in-memory store that outlives every unit and writer call, standing in for
/// the immutable Blob store behind <see cref="IEvidenceWriter"/>. It is never registered by a product host, so no
/// product store can start with it.
/// </summary>
/// <remarks>
/// <para>
/// Every document has deterministic canonical bytes, and its content hash is their SHA-256. Paths are create-only:
/// writing an existing path adopts it only when it is the same decision (a record or seal that differs only in its
/// time, an identical manifest) and returns the original receipt, keeping the original bytes and time; anything else
/// at that path fails closed with <see cref="PlacementUnavailableException"/>. Records are named with
/// <see cref="EvidenceReceipt.ForRecord"/>, the product's one formatter.
/// </para>
/// <para>
/// <see cref="FailNext"/> injects one fault at a boundary: a failure before the write (nothing durable), a lost response
/// (durable, but the caller sees a failure) or an unavailable read. Thread-safe.
/// </para>
/// </remarks>
internal sealed class DurableEvidenceStore(TimeProvider? clock = null) : IEvidenceWriter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, StoredRecord> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, StoredManifest> _manifests = [];
    private readonly Dictionary<Guid, StoredSeal> _seals = [];
    private readonly Dictionary<Boundary, Fault> _faults = [];
    private readonly HashSet<Guid> _unreadableManifests = [];

    /// <summary>A kind of document, for fault injection and counting.</summary>
    public enum Boundary
    {
        /// <summary>An evidence record.</summary>
        Record,

        /// <summary>A manifest.</summary>
        Manifest,

        /// <summary>A seal.</summary>
        Seal,
    }

    /// <summary>A fault to inject once.</summary>
    public enum Fault
    {
        /// <summary>The next append at the boundary fails before anything is written.</summary>
        FailBeforeWrite,

        /// <summary>The next append at the boundary is written durably, then reports failure.</summary>
        LoseResponse,

        /// <summary>The next read at the boundary (get, verify or read) fails as unavailable.</summary>
        Unavailable,
    }

    /// <summary>Gets the clock that stamps each seal's time.</summary>
    public TimeProvider Clock { get; } = clock ?? TimeProvider.System;

    /// <summary>Injects one fault at <paramref name="boundary"/>, consumed by the next operation it applies to.</summary>
    public void FailNext(Boundary boundary, Fault fault)
    {
        lock (_gate)
        {
            _faults[boundary] = fault;
        }
    }

    /// <summary>The number of durable documents of a kind.</summary>
    public int Count(Boundary boundary)
    {
        lock (_gate)
        {
            return boundary switch
            {
                Boundary.Record => _records.Count,
                Boundary.Manifest => _manifests.Count,
                _ => _seals.Count,
            };
        }
    }

    /// <summary>The time written into the attempt's durable seal.</summary>
    public DateTimeOffset SealedUtc(Guid attemptId)
    {
        lock (_gate)
        {
            return _seals[attemptId].Utc;
        }
    }

    /// <summary>
    /// Gets or sets a hook awaited at the start of every append, before cancellation is checked: a test uses it to act
    /// at an exact point of a commit sequence (cancel, or change SQL under the unit) before the append proceeds.
    /// </summary>
    public Func<Boundary, Task>? BeforeAppend { get; set; }

    /// <summary>Gets or sets a hook awaited after every append that returned its receipt: the document is durable.</summary>
    public Func<Boundary, Task>? AfterAppend { get; set; }

    /// <summary>Loses one record's bytes, as storage corruption or deletion would: a later read of it is unavailable.</summary>
    public void Lose(string blobName)
    {
        lock (_gate)
        {
            _records.Remove(blobName);
        }
    }

    /// <summary>Loses one attempt's manifest: a later read finds it definitively absent.</summary>
    public void LoseManifest(Guid attemptId)
    {
        lock (_gate)
        {
            _manifests.Remove(attemptId);
        }
    }

    /// <summary>Makes every later read of one attempt's manifest fail as unavailable.</summary>
    public void MakeManifestUnreadable(Guid attemptId)
    {
        lock (_gate)
        {
            _unreadableManifests.Add(attemptId);
        }
    }

    /// <summary>Replaces one attempt's stored manifest hash, as if different bytes were stored under its name.</summary>
    public void AlterManifestHash(Guid attemptId)
    {
        lock (_gate)
        {
            StoredManifest stored = _manifests[attemptId];
            string hash = stored.Receipt.ContentHash;
            _manifests[attemptId] = stored with { Receipt = new ManifestReceipt(attemptId, (hash[0] == '0' ? "1" : "0") + hash[1..]) };
        }
    }

    /// <summary>The attempts that have a durable manifest, whatever happened to them in SQL.</summary>
    public IReadOnlyList<Guid> ManifestAttempts()
    {
        lock (_gate)
        {
            return [.. _manifests.Keys];
        }
    }

    /// <inheritdoc/>
    public async Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await HookAsync(BeforeAppend, Boundary.Record).ConfigureAwait(false);
        var receipt = await AppendRecord(record, cancellationToken).ConfigureAwait(false);
        await HookAsync(AfterAppend, Boundary.Record).ConfigureAwait(false);
        return receipt;
    }

    /// <inheritdoc/>
    public async Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        await HookAsync(BeforeAppend, Boundary.Manifest).ConfigureAwait(false);
        var receipt = await AppendManifest(manifest, cancellationToken).ConfigureAwait(false);
        await HookAsync(AfterAppend, Boundary.Manifest).ConfigureAwait(false);
        return receipt;
    }

    /// <inheritdoc/>
    public async Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(seal);
        await HookAsync(BeforeAppend, Boundary.Seal).ConfigureAwait(false);
        var receipt = await AppendSeal(seal, cancellationToken).ConfigureAwait(false);
        await HookAsync(AfterAppend, Boundary.Seal).ConfigureAwait(false);
        return receipt;
    }

    private static Task HookAsync(Func<Boundary, Task>? hook, Boundary boundary) => hook is null ? Task.CompletedTask : hook(boundary);

    // The facts every ledger record must carry for a 412 to adopt it (IEvidenceWriter's adoption rule for the ledger stream).
    private static readonly string[] CommonLedgerFacts = ["fingerprint", "callerScopeHash", "grantDigest", "interactionKind"];

    private static bool HasFact(EvidenceRecord record, string name) =>
        record.Facts.TryGetValue(name, out string? value) && !string.IsNullOrEmpty(value);

    private Task<EvidenceReceipt> AppendRecord(EvidenceRecord record, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] bytes = Canonical(record, withTime: true);
        string decision = Encoding.UTF8.GetString(Canonical(record, withTime: false));
        EvidenceReceipt candidate = EvidenceReceipt.ForRecord(
            record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, Hash(bytes));
        lock (_gate)
        {
            Fault? fault = TakeAppendFault(Boundary.Record);
            if (_records.TryGetValue(candidate.BlobName, out StoredRecord? existing))
            {
                // A ClaimFacts payload adopts as production's writer does: the stored payload must be the candidate's,
                // and its ciphertext hash the one the candidate (the frozen draft) carries. Nothing is decrypted.
                bool payloadAdopts = (existing.Record.Payload, record.Payload) switch
                {
                    (null, null) => true,
                    ({ } stored, { } frozen) => ProtectedPayload.CanAdoptClaimFacts(stored, frozen, frozen.ComputeCiphertextHash()),
                    _ => false,
                };
                // As production's writer does, a ledger record adopts only when both carry every common ledger fact; the
                // equal decision then makes them identical. A missing one never adopts (IEvidenceWriter).
                bool ledgerFactsAdopt = record.Stream != EvidenceStream.Ledger
                    || CommonLedgerFacts.All(name => HasFact(existing.Record, name) && HasFact(record, name));
                return existing.Decision == decision && payloadAdopts && ledgerFactsAdopt
                    ? Task.FromResult(existing.Receipt)
                    : throw new PlacementUnavailableException();
            }

            if (fault == Fault.FailBeforeWrite)
            {
                throw new PlacementUnavailableException();
            }

            _records[candidate.BlobName] = new StoredRecord(record, candidate, decision);
            return fault == Fault.LoseResponse ? throw new PlacementUnavailableException() : Task.FromResult(candidate);
        }
    }

    private Task<ManifestReceipt> AppendManifest(EvidenceManifest manifest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string canonical = Canonical(manifest);
        var candidate = new ManifestReceipt(manifest.AttemptId, Hash(Encoding.UTF8.GetBytes(canonical)));
        lock (_gate)
        {
            Fault? fault = TakeAppendFault(Boundary.Manifest);
            if (_manifests.TryGetValue(manifest.AttemptId, out StoredManifest? existing))
            {
                return existing.Canonical == canonical ? Task.FromResult(existing.Receipt) : throw new PlacementUnavailableException();
            }

            if (fault == Fault.FailBeforeWrite)
            {
                throw new PlacementUnavailableException();
            }

            _manifests[manifest.AttemptId] = new StoredManifest(manifest, candidate, canonical);
            return fault == Fault.LoseResponse ? throw new PlacementUnavailableException() : Task.FromResult(candidate);
        }
    }

    /// <inheritdoc/>
    public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfUnavailable(Boundary.Manifest);
            if (_unreadableManifests.Contains(attemptId))
            {
                throw new PlacementUnavailableException();
            }

            return Task.FromResult<(EvidenceManifest, ManifestReceipt)?>(
                _manifests.TryGetValue(attemptId, out StoredManifest? stored) ? (stored.Manifest, stored.Receipt) : null);
        }
    }

    /// <inheritdoc/>
    public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfUnavailable(Boundary.Record);
            return _records.TryGetValue(receipt.BlobName, out StoredRecord? stored) && stored.Receipt == receipt
                ? Task.FromResult(stored.Record)
                : throw new PlacementUnavailableException();
        }
    }

    private Task<SealReceipt> AppendSeal(CommitSeal seal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Guid attempt = seal.Manifest.AttemptId;
        DateTimeOffset utc = Clock.GetUtcNow();
        string binding = Canonical(seal);
        lock (_gate)
        {
            Fault? fault = TakeAppendFault(Boundary.Seal);
            if (_seals.TryGetValue(attempt, out StoredSeal? existing))
            {
                // The same attempt, manifest and mapping: adopt the original bytes, time and receipt.
                return existing.Binding == binding ? Task.FromResult(existing.Receipt) : throw new PlacementUnavailableException();
            }

            if (fault == Fault.FailBeforeWrite)
            {
                throw new PlacementUnavailableException();
            }

            byte[] bytes = Encoding.UTF8.GetBytes(binding + "\nsealedUtc=" + utc.ToString("O", CultureInfo.InvariantCulture));
            var receipt = new SealReceipt(seal, Hash(bytes));
            _seals[attempt] = new StoredSeal(receipt, binding, utc);
            return fault == Fault.LoseResponse ? throw new PlacementUnavailableException() : Task.FromResult(receipt);
        }
    }

    /// <inheritdoc/>
    public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfUnavailable(Boundary.Seal);
            return Task.FromResult(_seals.TryGetValue(attemptId, out StoredSeal? stored) ? stored.Receipt : null);
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] Canonical(EvidenceRecord record, bool withTime)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"record v1\nattempt={record.AttemptId:D}\nstream={record.Stream}\nkey={record.RecordKey}\n")
            .Append(CultureInfo.InvariantCulture, $"sequence={record.Sequence}\ntransition={record.Transition}\n")
            .Append(CultureInfo.InvariantCulture, $"target={record.Target.ShardAlias.Value}/{record.Target.Generation}/{record.Target.PlacementEpoch}\n")
            .Append(CultureInfo.InvariantCulture, $"activation={record.ActivationId:D}\nprev={record.PrevHash}\n");
        foreach (KeyValuePair<string, string> fact in record.Facts.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture, $"fact {fact.Key}={fact.Value}\n");
        }

        if (record.Payload is { } payload)
        {
            text.Append(CultureInfo.InvariantCulture, $"payload {payload.KeyVersion}:{Convert.ToBase64String(payload.Ciphertext)}\n");
        }

        if (withTime)
        {
            text.Append(CultureInfo.InvariantCulture, $"utc={record.Utc:O}\n");
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static string Canonical(EvidenceManifest manifest)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"manifest v1\nattempt={manifest.AttemptId:D}\nactivation={manifest.ActivationId:D}\nbinding={manifest.UnitBinding}\n");
        foreach (ManifestMember member in manifest.Members)
        {
            text.Append(CultureInfo.InvariantCulture, $"member {member.Receipt.BlobName} {member.Receipt.ContentHash} <- {member.Predecessor?.BlobName ?? "-"} {member.Predecessor?.ContentHash ?? "-"}\n");
        }

        foreach (PlacementLockKey key in manifest.AffectedKeys.Keys)
        {
            text.Append(CultureInfo.InvariantCulture, $"key {key.Class}:{key.Keyed}:{key.KeyId}\n");
        }

        foreach (ManifestReceipt dependency in manifest.Dependencies)
        {
            text.Append(CultureInfo.InvariantCulture, $"dependency {dependency.BlobName} {dependency.ContentHash}\n");
        }

        return text.ToString();
    }

    // The seal's binding: everything but its time.
    private static string Canonical(CommitSeal seal)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"seal v1\nmanifest={seal.Manifest.BlobName} {seal.Manifest.ContentHash}\n")
            .Append(CultureInfo.InvariantCulture, $"range={seal.Range.ActivationId:D} {seal.Range.First} {seal.Range.Count}\n");
        foreach (EvidenceReceipt mutation in seal.Mutations)
        {
            text.Append(CultureInfo.InvariantCulture, $"mutation {mutation.BlobName} {mutation.ContentHash}\n");
        }

        return text.ToString();
    }

    private Fault? TakeAppendFault(Boundary boundary) =>
        _faults.TryGetValue(boundary, out Fault fault) && fault is Fault.FailBeforeWrite or Fault.LoseResponse && _faults.Remove(boundary)
            ? fault
            : null;

    private void ThrowIfUnavailable(Boundary boundary)
    {
        if (_faults.TryGetValue(boundary, out Fault fault) && fault == Fault.Unavailable)
        {
            _faults.Remove(boundary);
            throw new PlacementUnavailableException();
        }
    }

    private sealed record StoredRecord(EvidenceRecord Record, EvidenceReceipt Receipt, string Decision);

    private sealed record StoredManifest(EvidenceManifest Manifest, ManifestReceipt Receipt, string Canonical);

    private sealed record StoredSeal(SealReceipt Receipt, string Binding, DateTimeOffset Utc);
}
