using System.Text.RegularExpressions;

namespace Ignixa.Federation.Core.Evidence;

/// <summary>The durable proof that one evidence record was committed.</summary>
/// <param name="BlobName">The create-only blob that holds the record: <c>{stream}/{sha256hex(recordKeyBytes)}/{sequence:D10}.json</c>.</param>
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
        return BlobNamePattern().IsMatch(blobName)
            ? blobName
            : throw new ArgumentException("Must be {stream}/{64 lowercase hex}/{sequence:D10}.json.", nameof(blobName));
    }

    [GeneratedRegex(@"\A(?:placement|ledger)/[0-9a-f]{64}/[0-9]{10,}\.json\z", RegexOptions.CultureInvariant)]
    private static partial Regex BlobNamePattern();
}
