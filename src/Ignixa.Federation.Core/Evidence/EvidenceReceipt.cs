using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>Proof of durable record bytes, not of SQL commit, canonical membership or permission to send.</summary>
/// <remarks>
/// The create-only blob: <c>attempts/{attemptId:D}/{stream}/{sha256hex(recordKeyBytes)}/{sequence:D10}.json</c>. The
/// sequence is a positive <see cref="long"/> written exactly as its invariant <c>D10</c> form. That the name belongs to
/// a particular record is checked where names are generated and read, not here.
/// </remarks>
public sealed partial record EvidenceReceipt
{
    /// <summary>Gets the name of the blob that holds the record.</summary>
    public string BlobName { get; }

    /// <summary>Gets the SHA-256 of the record's canonical bytes.</summary>
    public string ContentHash { get; }

    /// <summary>Gets the physical attempt, not part of the logical chain position.</summary>
    public Guid AttemptId { get; }

    /// <summary>Gets the chain parsed from <see cref="BlobName"/>: <c>{stream}/{sha256hex(recordKeyBytes)}</c>.</summary>
    public string Chain { get; }

    /// <summary>Gets the positive sequence parsed from <see cref="BlobName"/>.</summary>
    public long Sequence { get; }

    /// <summary>
    /// Builds the receipt of one record from its typed logical position, naming it with the same formatter the writer
    /// uses and then parsing the name back through <see cref="EvidenceReceipt(string, string)"/>, so there is one name
    /// shape and one construction path.
    /// </summary>
    /// <remarks>
    /// It grants no new authority. A receipt is a claimed reference to durable bytes, read back from SQL or returned by a
    /// writer; it proves nothing until the evidence store reads and verifies the bytes it names
    /// (<see cref="IEvidenceWriter.ReadRecordAsync"/>).
    /// </remarks>
    /// <param name="attemptId">The nonempty physical attempt that wrote the record.</param>
    /// <param name="stream">The record's stream.</param>
    /// <param name="recordKey">The record key's 32 bytes (the decoded keyed identifier); only their SHA-256 is kept.</param>
    /// <param name="sequence">The positive position in the chain.</param>
    /// <param name="contentHash">The SHA-256 of the record's canonical bytes, 64 lowercase hex characters.</param>
    /// <returns>The receipt.</returns>
    /// <exception cref="ArgumentException">
    /// The attempt is empty, the stream is undefined, the key is not 32 bytes, the sequence is not positive, or the
    /// content hash is not 64 lowercase hex characters.
    /// </exception>
    public static EvidenceReceipt ForRecord(Guid attemptId, EvidenceStream stream, ReadOnlySpan<byte> recordKey, long sequence, string contentHash)
    {
        if (attemptId == Guid.Empty)
        {
            throw new ArgumentException("Must not be empty.", nameof(attemptId));
        }

        if (!Enum.IsDefined(stream))
        {
            throw new ArgumentException("Unknown evidence stream.", nameof(stream));
        }

        if (recordKey.Length != RecordKeyLength)
        {
            throw new ArgumentException($"Must be exactly {RecordKeyLength} bytes.", nameof(recordKey));
        }

        if (sequence < 1)
        {
            throw new ArgumentException("Must be positive.", nameof(sequence));
        }

        return new EvidenceReceipt(RecordBlobName(attemptId, stream, recordKey, sequence), contentHash);
    }

    /// <summary>The length of a decoded record key: a keyed SHA-256 digest.</summary>
    internal const int RecordKeyLength = 32;

    /// <summary>The one stream text, in blob names and record bodies: <c>placement</c> or <c>ledger</c>.</summary>
    internal static string StreamName(EvidenceStream stream) => stream == EvidenceStream.Placement ? "placement" : "ledger";

    /// <summary>The one chain formatter: <c>{stream}/{sha256hex(recordKeyBytes)}</c>.</summary>
    internal static string ChainName(EvidenceStream stream, ReadOnlySpan<byte> recordKey) =>
        $"{StreamName(stream)}/{Convert.ToHexStringLower(SHA256.HashData(recordKey))}";

    /// <summary>The one record blob name formatter: <c>attempts/{attemptId:D}/{chain}/{sequence:D10}.json</c>.</summary>
    internal static string RecordBlobName(Guid attemptId, EvidenceStream stream, ReadOnlySpan<byte> recordKey, long sequence) =>
        string.Create(CultureInfo.InvariantCulture, $"attempts/{attemptId:D}/{ChainName(stream, recordKey)}/{sequence:D10}.json");

    /// <summary>Checks the canonical attempt path and SHA-256 of the stored bytes.</summary>
    public EvidenceReceipt(string blobName, string contentHash)
    {
        ArgumentNullException.ThrowIfNull(blobName);
        Match match = BlobNamePattern().Match(blobName);
        string sequence = match.Groups["sequence"].Value;
        if (!match.Success || !Guid.TryParseExact(match.Groups["attempt"].Value, "D", out Guid attempt)
            || attempt == Guid.Empty
            || !long.TryParse(sequence, NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            || value < 1 || value.ToString("D10", CultureInfo.InvariantCulture) != sequence)
        {
            throw new ArgumentException(
                "Expected an attempt-scoped canonical record name with a positive long sequence.", nameof(blobName));
        }

        BlobName = blobName;
        ContentHash = EvidenceGuard.Sha256Hex(contentHash, nameof(contentHash));
        AttemptId = attempt;
        Chain = match.Groups["chain"].Value;
        Sequence = value;
    }

    [GeneratedRegex(@"\Aattempts/(?<attempt>[0-9a-f-]{36})/(?<chain>(?:placement|ledger)/[0-9a-f]{64})/(?<sequence>[0-9]{10,19})\.json\z", RegexOptions.CultureInvariant)]
    private static partial Regex BlobNamePattern();
}
