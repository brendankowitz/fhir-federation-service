using System.Globalization;
using System.Text.Json;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// The revocation record's storage (design §7.4.1, #134), a separate mount that can fail or hang on its own; the key ring
/// cycle bounds every call.
/// </summary>
internal interface IContinuationRevocationRecord
{
    /// <summary>Reads the marker and every entry.</summary>
    /// <returns>The entries, or why the record can't be used; never throws for storage failures.</returns>
    RevocationRecordReading Read();

    /// <summary>Writes an entry owner-only under its final name in one step, if it isn't there already.</summary>
    /// <param name="entry">The entry to write.</param>
    /// <exception cref="IOException">The record isn't provisioned or can't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The record can't be written.</exception>
    void Write(RevocationEntry entry);
}

/// <summary>
/// The revocation record (design §7.4.1, #134): a directory outside the key ring, kept out of the ring's backups, holding
/// one file per revocation the ring has shown. A ring restored from a backup that predates a revocation reinstates the
/// revoked key; the record is how every replica still refuses it. Like the ring, it reads and writes only once the
/// operator's marker (<see cref="MarkerFileName"/>) is present, so an unmounted path is never mistaken for an empty
/// record, and it writes each entry owner-only under its final name in one step.
/// </summary>
internal sealed class ContinuationRevocationRecord(DirectoryInfo directory) : IContinuationRevocationRecord
{
    /// <summary>
    /// The file the operator creates once in the record's directory, holding a random id (for example a GUID). The id is
    /// how startup finds the record inside the ring, wherever the configured paths seem to point.
    /// </summary>
    public const string MarkerFileName = "ignixa-revocations.id";

    private const string EntryPrefix = "revoked-";
    private const string EntryExtension = ".json";

    /// <summary>Why the record can't be used; it names the setting, not the path.</summary>
    public const string NotProvisioned =
        $"The revocation record isn't provisioned: {ContinuationKeyRingSettings.SectionName}:RevocationsPath has no {MarkerFileName} marker holding an id. Mount its storage, or create the marker there once with a random id, for example a GUID.";

    private const UnixFileMode WritableByOthers = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

    /// <summary>The id in a record directory's marker.</summary>
    /// <param name="directory">The record's directory.</param>
    /// <returns>The id, or <see langword="null"/> when there is no marker or it holds only white space: not provisioned.</returns>
    /// <exception cref="IOException">The marker can't be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The marker can't be read.</exception>
    public static string? MarkerId(string directory)
    {
        string marker = System.IO.Path.Combine(directory, MarkerFileName);
        return File.Exists(marker) && File.ReadAllText(marker).Trim() is { Length: > 0 } id ? id : null;
    }

    /// <summary>Reads the marker and every entry.</summary>
    /// <returns>
    /// The entries; or <see cref="RevocationRecordStatus.Unavailable"/> when the marker is missing or holds no id, the
    /// directory can't be read or an entry is a symbolic link; or <see cref="RevocationRecordStatus.Invalid"/> when an
    /// entry can't be parsed, its name doesn't match its content, or it is a revoke-all dated beyond this replica's clock.
    /// </returns>
    public RevocationRecordReading Read()
    {
        try
        {
            if (MarkerId(directory.FullName) is null)
            {
                return RevocationRecordReading.Failed(RevocationRecordStatus.Unavailable, NotProvisioned);
            }

            // A fresh object, because FileSystemInfo caches its first stat and an operator's chmod must be seen next time.
            var current = new DirectoryInfo(directory.FullName);
            bool writableByOthers = !OperatingSystem.IsWindows() && (current.UnixFileMode & WritableByOthers) != 0;
            DateTimeOffset latest = DateTimeOffset.UtcNow + ContinuationKeyRing.MaxClockSkew;
            var entries = new List<RevocationEntry>();
            foreach (FileInfo file in current.EnumerateFiles(EntryPrefix + "*" + EntryExtension, SearchOption.TopDirectoryOnly))
            {
                // Entries hold only key ids and dates, so who can read them doesn't matter, and an SMB mount fixes every
                // file's mode anyway. A link could lead anywhere; the gateway never writes one.
                if (ContinuationKeyRingRepository.ExposureOf(file) == FileExposure.Link)
                {
                    return RevocationRecordReading.Failed(
                        RevocationRecordStatus.Unavailable, "A revocation record entry is a symbolic link; keep real entries in the record's directory.");
                }

                writableByOthers |= !OperatingSystem.IsWindows() && (file.UnixFileMode & WritableByOthers) != 0;
                if (RevocationEntry.Parse(file.Name, File.ReadAllBytes(file.FullName)) is not { } entry)
                {
                    return RevocationRecordReading.Failed(
                        RevocationRecordStatus.Invalid,
                        "A revocation record entry can't be read as a revocation, or its name doesn't match its content; no key is honoured until it is fixed.");
                }

                // Every key created before it, including any key this replica could create now, would be revoked.
                if (entry.Before > latest)
                {
                    return RevocationRecordReading.Failed(
                        RevocationRecordStatus.Invalid,
                        "A revocation record entry revokes every key created before a date beyond this replica's clock; no key is honoured until it is removed or the clock is fixed.");
                }

                entries.Add(entry);
            }

            return new RevocationRecordReading(RevocationRecordStatus.Read, entries, null) { WritableByOthers = writableByOthers };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return RevocationRecordReading.Failed(RevocationRecordStatus.Unavailable, "The revocation record can't be read.");
        }
    }
    /// <summary>Writes an entry owner-only under its final name in one step; an entry a peer already wrote is kept.</summary>
    /// <param name="entry">The entry to write.</param>
    /// <exception cref="IOException">The record isn't provisioned or can't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The record can't be written.</exception>
    public void Write(RevocationEntry entry)
    {
        if (MarkerId(directory.FullName) is null)
        {
            throw new IOException(NotProvisioned);
        }

        string temporary = System.IO.Path.Combine(directory.FullName, $"{Guid.NewGuid():N}.tmp");
        string final = System.IO.Path.Combine(directory.FullName, entry.FileName);
        try
        {
            using (FileStream stream = ContinuationKeyRingRepository.CreateOwnerOnly(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(entry.Content.Span);
            }

            try
            {
                File.Move(temporary, final, overwrite: false);
            }
            catch (IOException) when (File.Exists(final))
            {
                // A peer recorded the same revocation first.
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

}

/// <summary>One read of the revocation record.</summary>
/// <param name="Status">Read, unavailable or invalid.</param>
/// <param name="Entries">Every entry, when read.</param>
/// <param name="Problem">Why it couldn't be used; names settings, never paths.</param>
internal sealed record RevocationRecordReading(RevocationRecordStatus Status, IReadOnlyList<RevocationEntry> Entries, string? Problem)
{
    /// <summary>Gets a value indicating whether users other than the owner may write the directory or an entry (Linux).</summary>
    public bool WritableByOthers { get; init; }

    public static RevocationRecordReading Failed(RevocationRecordStatus status, string problem) => new(status, [], problem);
}

/// <summary>
/// One revocation in the record: a key (<c>revoked-&lt;key id, N format&gt;.json</c>), or a revoke-all
/// (<c>revoked-before-&lt;UTC ticks&gt;.json</c>) that revokes every key created before its date, as Data Protection's
/// <c>RevokeAllKeys</c> does. Its name always matches its content.
/// </summary>
internal sealed class RevocationEntry
{
    private const int Version = 1;

    private RevocationEntry(string fileName, Guid? key, DateTimeOffset? before, byte[] content)
    {
        FileName = fileName;
        Key = key;
        Before = before;
        Content = content;
    }

    public string FileName { get; }

    /// <summary>Gets the revoked key, or <see langword="null"/> for a revoke-all.</summary>
    public Guid? Key { get; }

    /// <summary>Gets the revoke-all date, or <see langword="null"/> for one key.</summary>
    public DateTimeOffset? Before { get; }

    /// <summary>Gets the entry as stored, written back unchanged if it disappears.</summary>
    public ReadOnlyMemory<byte> Content { get; }

    public static RevocationEntry ForKey(Guid key, DateTimeOffset seen) =>
        new(KeyFileName(key), key, null, Serialize(writer => writer.WriteString("key", key.ToString("D")), seen));

    public static RevocationEntry ForBefore(DateTimeOffset before, DateTimeOffset seen) =>
        new(BeforeFileName(before), null, before, Serialize(writer => writer.WriteString("before", Utc(before)), seen));

    /// <summary>
    /// Whether this entry revokes a key. A revoke-all revokes keys created strictly before its date, the comparison Data
    /// Protection itself makes for <c>RevokeAllKeys</c>: a key created at the revocation date exactly is not revoked.
    /// </summary>
    public bool Revokes(Guid key, DateTimeOffset created) => Key == key || created < Before;

    /// <summary>Parses an entry read from the record.</summary>
    /// <returns>The entry, or <see langword="null"/> when it isn't one, or its name doesn't match its content.</returns>
    public static RevocationEntry? Parse(string fileName, byte[] content)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (!fields.TryAdd(property.Name, property.Value))
                {
                    return null;
                }
            }

            if (fields.Count != 3
                || !fields.TryGetValue("v", out JsonElement version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out int v) || v != Version
                || !fields.TryGetValue("seen", out JsonElement seen) || ParseUtc(seen) is null)
            {
                return null;
            }

            if (fields.TryGetValue("key", out JsonElement key))
            {
                return key.ValueKind == JsonValueKind.String && Guid.TryParseExact(key.GetString(), "D", out Guid id)
                    && string.Equals(fileName, KeyFileName(id), StringComparison.Ordinal)
                    ? new RevocationEntry(fileName, id, null, content)
                    : null;
            }

            return fields.TryGetValue("before", out JsonElement before) && ParseUtc(before) is { } date
                && string.Equals(fileName, BeforeFileName(date), StringComparison.Ordinal)
                ? new RevocationEntry(fileName, null, date, content)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string KeyFileName(Guid key) => $"revoked-{key:N}.json";

    private static string BeforeFileName(DateTimeOffset before) => string.Create(CultureInfo.InvariantCulture, $"revoked-before-{before.UtcTicks}.json");

    private static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseUtc(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text && text.EndsWith('Z', StringComparison.Ordinal)
        && DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
        && parsed.Offset == TimeSpan.Zero
            ? parsed
            : null;

    private static byte[] Serialize(Action<Utf8JsonWriter> subject, DateTimeOffset seen)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            subject(writer);
            writer.WriteString("seen", Utc(seen));
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }
}
