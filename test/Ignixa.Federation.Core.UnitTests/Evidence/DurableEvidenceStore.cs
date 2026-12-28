using System.Security.Cryptography;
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
/// It keeps only bytes, as the Blob store will: each document's canonical encoding (<see cref="EvidenceRecord.Encode"/>,
/// <see cref="EvidenceManifest.Encode"/>, <see cref="CommitSeal.Encode"/>), whose SHA-256 is its content hash. Every
/// read and every adoption decodes those bytes through the strict decoder, so the evidence suite runs through the real
/// codec. Bytes that do not decode under their receipt fail closed with <see cref="PlacementUnavailableException"/>.
/// </para>
/// <para>
/// Paths are create-only: writing an existing path adopts it only when it is the same decision and returns the
/// original receipt, keeping the original bytes. A record adopts by <see cref="EvidenceRecord.CanAdopt"/>, and a ledger
/// record only when both carry every common ledger fact (<see cref="IEvidenceWriter"/>), so a retry
/// at another time adopts; a manifest or seal adopts only identical bytes, which a seal of the same decision always
/// has, since it holds no time. Anything else at that path fails closed. Records are named with
/// <see cref="EvidenceReceipt.ForRecord"/>, the product's one formatter.
/// </para>
/// <para>
/// <see cref="FailNext"/> injects one fault at a boundary: a failure before the write (nothing durable), a lost response
/// (durable, but the caller sees a failure) or an unavailable read. Thread-safe. Linked into the SQL placement tests,
/// so it uses only Core's public API.
/// </para>
/// </remarks>
internal sealed class DurableEvidenceStore : IEvidenceWriter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Stored<EvidenceReceipt>> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Stored<ManifestReceipt>> _manifests = [];
    private readonly Dictionary<Guid, byte[]> _seals = [];
    private readonly Dictionary<Boundary, int> _writes = [];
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

    /// <summary>
    /// Gets or sets a hook awaited at the start of every append, before cancellation is checked: a test uses it to act
    /// at an exact point of a commit sequence (cancel, or change SQL under the unit) before the append proceeds.
    /// </summary>
    public Func<Boundary, Task>? BeforeAppend { get; set; }

    /// <summary>Gets or sets a hook awaited after every append that returned its receipt: the document is durable.</summary>
    public Func<Boundary, Task>? AfterAppend { get; set; }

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

    /// <summary>
    /// The number of physical writes of a kind: bytes put at a path. An adoption is not a write. It differs from
    /// <see cref="Count"/> only after <see cref="Lose"/> or <see cref="LoseManifest"/> removed an object, which a later
    /// append may write again. Seals are write-once and never removed, so for seals it equals <see cref="Count"/>.
    /// </summary>
    public int Writes(Boundary boundary)
    {
        lock (_gate)
        {
            return _writes.GetValueOrDefault(boundary);
        }
    }

    /// <summary>A copy of one attempt's stored seal bytes, or <see langword="null"/> when it has none.</summary>
    public byte[]? SealBytes(Guid attemptId)
    {
        lock (_gate)
        {
            return _seals.TryGetValue(attemptId, out byte[]? bytes) ? [.. bytes] : null;
        }
    }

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

    /// <summary>
    /// Replaces one attempt's stored manifest with a different, valid manifest under the same name (another unit
    /// binding), so a later read returns a receipt whose hash differs from the one the attempt recorded.
    /// </summary>
    public void AlterManifestHash(Guid attemptId)
    {
        lock (_gate)
        {
            EvidenceManifest stored = DecodeManifest(_manifests[attemptId]);
            string binding = (stored.UnitBinding[0] == '0' ? "1" : "0") + stored.UnitBinding[1..];
            byte[] bytes = new EvidenceManifest(
                attemptId, stored.ActivationId, binding, stored.Members, stored.AffectedKeys.Keys, stored.Dependencies).Encode();
            _manifests[attemptId] = new Stored<ManifestReceipt>(bytes, new ManifestReceipt(attemptId, Hash(bytes)));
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
                _manifests.TryGetValue(attemptId, out Stored<ManifestReceipt>? stored) ? (DecodeManifest(stored), stored.Receipt) : null);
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

            // The decoder checks the bytes against the receipt: their hash, and the attempt and position its name holds.
            return _records.TryGetValue(receipt.BlobName, out Stored<EvidenceReceipt>? stored)
                ? Task.FromResult(Decoded(() => EvidenceRecord.Decode(stored.Bytes, receipt)))
                : throw new PlacementUnavailableException();
        }
    }

    /// <inheritdoc/>
    public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ThrowIfUnavailable(Boundary.Seal);
            if (!_seals.TryGetValue(attemptId, out byte[]? sealBytes))
            {
                return Task.FromResult<SealReceipt?>(null);
            }

            // As a Blob reader must, it holds only the two documents' bytes: the manifest verifies under the hash of its
            // own stored bytes, and the seal decodes only when it is the one seal that manifest derives, so a seal whose
            // stored manifest hash is not that manifest's fails its re-encoding comparison.
            if (_unreadableManifests.Contains(attemptId) || !_manifests.TryGetValue(attemptId, out Stored<ManifestReceipt>? manifest))
            {
                throw new PlacementUnavailableException();
            }

            var named = new ManifestReceipt(attemptId, Hash(manifest.Bytes));
            EvidenceManifest verified = Decoded(() => EvidenceManifest.Decode(manifest.Bytes, named));
            CommitSeal seal = Decoded(() => CommitSeal.Decode(sealBytes, verified, named));
            return Task.FromResult<SealReceipt?>(new SealReceipt(seal, Hash(sealBytes)));
        }
    }

    private static Task HookAsync(Func<Boundary, Task>? hook, Boundary boundary) => hook is null ? Task.CompletedTask : hook(boundary);

    // The facts every ledger record must carry for a 412 to adopt it (IEvidenceWriter's adoption rule for the ledger stream).
    private static readonly string[] CommonLedgerFacts = ["fingerprint", "callerScopeHash", "grantDigest", "interactionKind"];

    private static bool HasFact(EvidenceRecord record, string name) =>
        record.Facts.TryGetValue(name, out string? value) && !string.IsNullOrEmpty(value);

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // Stored bytes that do not decode under their receipt are invalid evidence, which fails closed, never as absence.
    private static T Decoded<T>(Func<T> decode)
    {
        try
        {
            return decode();
        }
        catch (InvalidDataException)
        {
            throw new PlacementUnavailableException();
        }
    }

    private static EvidenceManifest DecodeManifest(Stored<ManifestReceipt> stored) =>
        Decoded(() => EvidenceManifest.Decode(stored.Bytes, stored.Receipt));

    private Task<EvidenceReceipt> AppendRecord(EvidenceRecord record, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] bytes = record.Encode();
        EvidenceReceipt candidate = EvidenceReceipt.ForRecord(
            record.AttemptId, record.Stream, Convert.FromHexString(record.RecordKey), record.Sequence, Hash(bytes));
        lock (_gate)
        {
            Fault? fault = TakeAppendFault(Boundary.Record);
            if (_records.TryGetValue(candidate.BlobName, out Stored<EvidenceReceipt>? existing))
            {
                EvidenceRecord stored = Decoded(() => EvidenceRecord.Decode(existing.Bytes, existing.Receipt));

                // As production's writer does, a ledger record adopts only when both carry every common ledger fact; the
                // equal decision then makes them identical. A missing one never adopts (IEvidenceWriter).
                bool ledgerFactsAdopt = record.Stream != EvidenceStream.Ledger
                    || CommonLedgerFacts.All(name => HasFact(stored, name) && HasFact(record, name));
                return EvidenceRecord.CanAdopt(stored, record) && ledgerFactsAdopt
                    ? Task.FromResult(existing.Receipt)
                    : throw new PlacementUnavailableException();
            }

            if (fault == Fault.FailBeforeWrite)
            {
                throw new PlacementUnavailableException();
            }

            _records[candidate.BlobName] = new Stored<EvidenceReceipt>(bytes, candidate);
            Wrote(Boundary.Record);
            return fault == Fault.LoseResponse ? throw new PlacementUnavailableException() : Task.FromResult(candidate);
        }
    }

    private Task<ManifestReceipt> AppendManifest(EvidenceManifest manifest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] bytes = manifest.Encode();
        var candidate = new ManifestReceipt(manifest.AttemptId, Hash(bytes));
        lock (_gate)
        {
            Fault? fault = TakeAppendFault(Boundary.Manifest);
            if (_manifests.TryGetValue(manifest.AttemptId, out Stored<ManifestReceipt>? existing))
            {
                return existing.Bytes.AsSpan().SequenceEqual(bytes) ? Task.FromResult(existing.Receipt) : throw new PlacementUnavailableException();
            }

            if (fault == Fault.FailBeforeWrite)
            {
                throw new PlacementUnavailableException();
            }

            _manifests[manifest.AttemptId] = new Stored<ManifestReceipt>(bytes, candidate);
            Wrote(Boundary.Manifest);
            return fault == Fault.LoseResponse ? throw new PlacementUnavailableException() : Task.FromResult(candidate);
        }
    }

    private Task<SealReceipt> AppendSeal(CommitSeal seal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Guid attempt = seal.Manifest.AttemptId;
        byte[] bytes = seal.Encode();
        lock (_gate)
        {
            Fault? fault = TakeAppendFault(Boundary.Seal);
            if (_seals.TryGetValue(attempt, out byte[]? existing))
            {
                // The same attempt, manifest and mapping encode to the same bytes: adopt them, so the receipt is the original's.
                return existing.AsSpan().SequenceEqual(bytes)
                    ? Task.FromResult(new SealReceipt(seal, Hash(existing)))
                    : throw new PlacementUnavailableException();
            }

            if (fault == Fault.FailBeforeWrite)
            {
                throw new PlacementUnavailableException();
            }

            _seals[attempt] = bytes;
            Wrote(Boundary.Seal);
            return fault == Fault.LoseResponse ? throw new PlacementUnavailableException() : Task.FromResult(new SealReceipt(seal, Hash(bytes)));
        }
    }

    private void Wrote(Boundary boundary) => _writes[boundary] = _writes.GetValueOrDefault(boundary) + 1;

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

    // A durable document: its canonical bytes and the receipt they were written under.
    private sealed record Stored<TReceipt>(byte[] Bytes, TReceipt Receipt);
}
