using System.Globalization;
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

    internal string Chain { get; }

    internal long Sequence { get; }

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
