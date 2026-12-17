using System.Globalization;
using System.Text.RegularExpressions;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>The durable proof that one evidence record was committed.</summary>
/// <param name="BlobName">
/// The create-only blob that holds the record: <c>{stream}/{sha256hex(recordKeyBytes)}/{sequence:D10}.json</c>. The
/// sequence is a positive <see cref="long"/> written exactly as its invariant <c>D10</c> form. That the name belongs to
/// a particular record is checked where names are generated and read, not here.
/// </param>
/// <param name="ContentHash">The SHA-256 of the record's canonical bytes, as 64 lowercase hex characters; the next record's predecessor hash.</param>
public sealed partial record EvidenceReceipt(string BlobName, string ContentHash)
{
    /// <summary>Gets the name of the blob that holds the record.</summary>
    public string BlobName { get; } = ValidBlobName(BlobName);

    /// <summary>Gets the SHA-256 of the record's canonical bytes.</summary>
    public string ContentHash { get; } = EvidenceGuard.Sha256Hex(ContentHash, nameof(ContentHash));

    private static string ValidBlobName(string blobName)
    {
        ArgumentNullException.ThrowIfNull(blobName);
        Match match = BlobNamePattern().Match(blobName);
        string sequence = match.Groups["sequence"].Value;
        bool canonical = match.Success
            && long.TryParse(sequence, NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            && value >= 1
            && value.ToString("D10", CultureInfo.InvariantCulture) == sequence;
        return canonical
            ? blobName
            : throw new ArgumentException(
                "Must be {stream}/{64 lowercase hex}/{sequence:D10}.json with a positive long sequence.", nameof(blobName));
    }

    [GeneratedRegex(@"\A(?:placement|ledger)/[0-9a-f]{64}/(?<sequence>[0-9]{10,19})\.json\z", RegexOptions.CultureInvariant)]
    private static partial Regex BlobNamePattern();
}
