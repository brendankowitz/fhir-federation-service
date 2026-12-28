using System.Globalization;
using System.Text.Json;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>
/// The revocation record's storage (design §7.4.1, #134), a separate mount that can fail or hang on its own; the key ring
/// cycle bounds every call.
/// </summary>
internal interface IContinuationRevocationRecord
{
    /// <summary>Reads the marker and every entry, putting each finding into <paramref name="found"/> as it is made.</summary>
    /// <param name="found">Owned by this call: a caller that gives up on it still has what it found so far.</param>
    /// <returns>The entries, or why the record can't be used; never throws for storage failures.</returns>
    RevocationRecordReading Read(RevocationRecordSink found);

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
/// <param name="directory">The record's directory.</param>
/// <param name="inspecting">
/// Called with each entry file just before it is inspected (its link, mode and content); production passes none. Tests make
/// it throw to stand in for a file whose inspection fails: a stale handle, an I/O error, a file removed meanwhile.
/// </param>
internal sealed class ContinuationRevocationRecord(DirectoryInfo directory, Action<FileSystemInfo>? inspecting = null) : IContinuationRevocationRecord
{
    /// <summary>
    /// The file the operator creates once in the record's directory, holding a random id (for example a GUID). The id is
    /// how startup finds the record inside the ring, wherever the configured paths seem to point.
    /// </summary>
    public const string MarkerFileName = "ignixa-revocations.id";

    /// <summary>The setting that names the record, for messages that must not name its path.</summary>
    public const string Setting = $"{ContinuationKeyRingSettings.SectionName}:RevocationsPath";

    /// <summary>Why the record can't be used; it names the setting, not the path.</summary>
    public const string NotProvisioned =
        $"The revocation record isn't provisioned: {Setting} has no {MarkerFileName} marker holding an id. Mount its storage, or create the marker there once with a random id, for example a GUID.";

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

    /// <summary>
    /// Reads the marker and every entry. An entry is known by its name: one whose content is unreadable, or doesn't match
    /// its name, is honoured from its name (and, when its content is a valid entry for something else, from that too) and
    /// reported as damaged, never repaired. Every name in the listing is judged before any file is touched, and every file
    /// is read whatever another one holds: each revocation a file names that is acceptable on its own (any but a revoke-all
    /// dated beyond this replica's clock) is found, whatever the status, so a revocation read once is never forgotten
    /// because something in the same directory was wrong, or because one file hangs.
    /// </summary>
    /// <param name="found">
    /// Where each finding goes as soon as it is made, so a caller that gives up on a read hung at a file still has every
    /// name and whatever else was found before the hang.
    /// </param>
    /// <returns>
    /// What <paramref name="found"/> holds at the end: the entries, with the worst problem found:
    /// <see cref="RevocationRecordStatus.Invalid"/> when a file that looks like an entry has a name that can't be read as
    /// one, or a file names a revoke-all dated beyond this replica's clock; otherwise
    /// <see cref="RevocationRecordStatus.Unavailable"/> when the marker is missing or holds no id, the directory can't be
    /// listed, an entry is a link or a directory (never followed), or an entry's file can't be inspected; either is still
    /// honoured from its name. The problem names the first file found with it. Only the marker failing ends the read early;
    /// a listing that fails part-way still has the files it listed inspected.
    /// </returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Whatever ends the read, every revocation already found is returned with the failure; none may be lost to an unexpected exception.")]
    public RevocationRecordReading Read(RevocationRecordSink found)
    {
        try
        {
            if (MarkerId(directory.FullName) is null)
            {
                found.Problem(RevocationRecordStatus.Unavailable, NotProvisioned);
                return found.Snapshot();
            }
        }
        catch (Exception)
        {
            found.Problem(RevocationRecordStatus.Unavailable, $"The revocation record ({Setting}) can't be read.");
            return found.Snapshot();
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset latest = now + ContinuationKeyRing.MaxClockSkew;
        string BeyondTheClock(string file) =>
            $"A revocation record entry ({file}, in {Setting}) revokes every key created before a date beyond this replica's clock; no key is honoured until it is removed or the clock is fixed.";

        // Takes what one subject revokes, unless it is a revoke-all dated beyond the clock: every key created before it,
        // including any key this replica could create now, would be revoked, so it is never taken in, and closes the gate.
        bool Acceptable(RevocationEntry subject, string file)
        {
            if (subject.Before > latest)
            {
                found.Problem(RevocationRecordStatus.Invalid, BeyondTheClock(file));
                return false;
            }

            return true;
        }

        // Every name first, before any file is touched: what the names say is found whatever then happens to a file,
        // including a file whose inspection hangs. Every entry with the prefix, whatever it is (a directory, or a link to
        // one, has an entry's name as much as a file does) and whatever the case of its name, so a name the reader can't use
        // is reported on every system alike. A name that can't be read: whatever the file was meant to revoke is unknown,
        // so no key is honoured until it is removed or renamed.
        var listed = new List<(FileSystemInfo File, bool Named, int FromName)>();
        try
        {
            // A fresh object, because FileSystemInfo caches its first stat and an operator's chmod must be seen next time.
            var current = new DirectoryInfo(directory.FullName);
            if (!OperatingSystem.IsWindows() && (current.UnixFileMode & WritableByOthers) != 0)
            {
                found.WritableByOthers();
            }

            foreach (FileSystemInfo file in current.EnumerateFileSystemInfos(RevocationEntry.NamePattern, Listing))
            {
                RevocationEntry? named = RevocationEntry.FromName(file.Name, now);
                int fromName = -1;
                if (named is null)
                {
                    found.Problem(RevocationRecordStatus.Invalid, UnreadableName(file.Name));
                }
                else if (Acceptable(named, file.Name))
                {
                    fromName = found.Named(named);
                }

                listed.Add((file, named is not null, fromName));
            }
        }
        catch (Exception)
        {
            // The directory or its listing: nothing more is listed; what was listed is still inspected below.
            found.Problem(RevocationRecordStatus.Unavailable, $"The revocation record ({Setting}) can't be read.");
        }

        // Then each file. Whatever fails here fails for this file only: it stays honoured from its name, the record is
        // reported unavailable, and the read goes on to the next file.
        foreach ((FileSystemInfo file, bool hasName, int fromName) in listed)
        {
            try
            {
                inspecting?.Invoke(file);

                // A link of any kind could lead anywhere, and the gateway writes neither a link nor a directory: neither is
                // followed, and the record is unavailable until it is replaced; its name is honoured meanwhile.
                if (file.LinkTarget is not null)
                {
                    found.Problem(
                        RevocationRecordStatus.Unavailable,
                        $"A revocation record entry ({file.Name}, in {Setting}) is a symbolic link; keep real entries in the record's directory.");
                    continue;
                }

                if (file is not FileInfo entryFile)
                {
                    found.Problem(
                        RevocationRecordStatus.Unavailable,
                        $"A revocation record entry ({file.Name}, in {Setting}) is a directory; keep real entries in the record's directory.");
                    continue;
                }

                // Entries hold only key ids and dates, so who can read them doesn't matter, and an SMB mount fixes every
                // file's mode anyway; who can write them does.
                if (!OperatingSystem.IsWindows() && (file.UnixFileMode & WritableByOthers) != 0)
                {
                    found.WritableByOthers();
                }

                RevocationEntry? content = ReadContent(entryFile);
                bool intact = hasName && content is not null && string.Equals(content.FileName, file.Name, StringComparison.Ordinal);
                if (fromName >= 0)
                {
                    // Kept as written when intact, so one that disappears is written back unchanged.
                    if (intact)
                    {
                        found.Intact(fromName, content!);
                    }
                    else
                    {
                        found.Damaged(file.Name);
                    }
                }

                // Content naming something else than the name: refused here, never recorded on the strength of a
                // damaged file. A valid entry in a file whose name can't be read is refused the same way.
                if (!intact && content is not null && Acceptable(content, file.Name))
                {
                    found.Doubtful(content);
                }
            }
            catch (Exception)
            {
                found.Problem(
                    RevocationRecordStatus.Unavailable,
                    $"A revocation record entry ({file.Name}, in {Setting}) can't be inspected; what its name revokes is refused meanwhile.");
                if (fromName >= 0)
                {
                    found.Damaged(file.Name);
                }
            }
        }

        return found.Snapshot();
    }
    // Top level only; every entry, hidden or not; names matched without regard to case on every system.
    private static readonly EnumerationOptions Listing = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        MatchCasing = MatchCasing.CaseInsensitive,
        IgnoreInaccessible = false,
    };

    /// <summary>How bad a status is: Invalid beats Unavailable, which beats Read.</summary>
    internal static int Rank(RevocationRecordStatus status) => status switch
    {
        RevocationRecordStatus.Invalid => 2,
        RevocationRecordStatus.Unavailable => 1,
        _ => 0,
    };

    private static string UnreadableName(string file) =>
        $"A file in the revocation record ({Setting}) looks like an entry but its name, {file}, can't be read as one; no key is honoured until it is removed or renamed.";

    // An entry's name has already been read, and says what it revokes; content that can't be read (access denied, an I/O
    // error on that file) is damaged like content that can't be parsed, so the entry is honoured from its name and the
    // rest of the record still applies.
    private static RevocationEntry? ReadContent(FileInfo file)
    {
        try
        {
            return RevocationEntry.ParseContent(File.ReadAllBytes(file.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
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

                // On disk before it gets its final name: after a power loss the name must never hold a partial entry.
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporary, final, overwrite: false);
            }
            catch (IOException) when (File.Exists(final))
            {
                // A peer recorded the same revocation first, or a damaged entry holds the name: neither is overwritten.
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
/// <param name="Entries">Every entry when read; when the read failed, the entries parsed before it did.</param>
/// <param name="Problem">Why it couldn't be used; names settings, never paths.</param>
internal sealed record RevocationRecordReading(RevocationRecordStatus Status, IReadOnlyList<RevocationEntry> Entries, string? Problem)
{
    /// <summary>Gets a value indicating whether users other than the owner may write the directory or an entry (Linux).</summary>
    public bool WritableByOthers { get; init; }

    /// <summary>Gets the valid entries found in damaged files' content, naming something else: refused, never recorded.</summary>
    public IReadOnlyList<RevocationEntry> Doubtful { get; init; } = [];

    /// <summary>Gets the names of the damaged entries, each honoured from its name.</summary>
    public IReadOnlyList<string> Damaged { get; init; } = [];

    public static RevocationRecordReading Failed(RevocationRecordStatus status, string problem) => new(status, [], problem);
}

/// <summary>
/// What one read of the record has found so far (#176): owned by that read, which adds to it as it goes, and read by the key
/// ring cycle, which may take a snapshot at any time, including while the read is hung at a file or after it was given up
/// on. Thread-safe; a snapshot is consistent and never changes afterwards.
/// </summary>
internal sealed class RevocationRecordSink
{
    private readonly Lock _lock = new();
    private readonly List<RevocationEntry> _entries = [];
    private readonly List<RevocationEntry> _doubtful = [];
    private readonly List<string> _damaged = [];
    private RevocationRecordStatus _status = RevocationRecordStatus.Read;
    private string? _problem;
    private bool _writableByOthers;

    /// <summary>Adds an entry found from its name.</summary>
    /// <returns>Where it is, for <see cref="Intact"/>.</returns>
    public int Named(RevocationEntry entry)
    {
        lock (_lock)
        {
            _entries.Add(entry);
            return _entries.Count - 1;
        }
    }

    /// <summary>Replaces an entry found from its name by its intact content, so it is written back as it was written.</summary>
    public void Intact(int index, RevocationEntry content)
    {
        lock (_lock)
        {
            _entries[index] = content;
        }
    }

    /// <summary>Adds a valid entry found in a damaged file's content, naming something else than its name.</summary>
    public void Doubtful(RevocationEntry entry)
    {
        lock (_lock)
        {
            _doubtful.Add(entry);
        }
    }

    /// <summary>Adds the name of an entry honoured from its name because its content is damaged or can't be read.</summary>
    public void Damaged(string name)
    {
        lock (_lock)
        {
            _damaged.Add(name);
        }
    }

    /// <summary>Notes that users other than the owner may write the directory or an entry.</summary>
    public void WritableByOthers()
    {
        lock (_lock)
        {
            _writableByOthers = true;
        }
    }

    /// <summary>Notes a problem: the worst so far is kept, and the first found with it.</summary>
    public void Problem(RevocationRecordStatus status, string message)
    {
        lock (_lock)
        {
            if (ContinuationRevocationRecord.Rank(status) > ContinuationRevocationRecord.Rank(_status))
            {
                _status = status;
                _problem = message;
            }
        }
    }

    /// <summary>Everything found so far, with the worst problem found so far.</summary>
    public RevocationRecordReading Snapshot()
    {
        lock (_lock)
        {
            return new RevocationRecordReading(_status, [.. _entries], _problem)
            {
                WritableByOthers = _writableByOthers,
                Doubtful = [.. _doubtful],
                Damaged = [.. _damaged],
            };
        }
    }
}
/// <summary>
/// One revocation in the record: a key (<c>revoked-&lt;key id, N format&gt;.json</c>), or a revoke-all
/// (<c>revoked-before-&lt;UTC ticks&gt;.json</c>) that revokes every key created before its date, as Data Protection's
/// <c>RevokeAllKeys</c> does. The name is what identifies it: a file whose content is damaged is still honoured from its
/// name.
/// </summary>
internal sealed class RevocationEntry
{
    /// <summary>
    /// The pattern of every file that looks like an entry, whatever its extension: <c>revoked-x.jsn</c> is an entry whose
    /// name can't be read, not a stray file to ignore.
    /// </summary>
    public const string NamePattern = Prefix + "*";

    private const int Version = 1;
    private const string Prefix = "revoked-";
    private const string BeforePrefix = "before-";
    private const string Extension = ".json";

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

    /// <summary>
    /// The revocation an entry's file name gives: <c>revoked-&lt;key id, N format&gt;.json</c> or
    /// <c>revoked-before-&lt;UTC ticks&gt;.json</c>. Its content, written back only if the file disappears, is the
    /// canonical one for that name.
    /// </summary>
    /// <param name="fileName">The file's name.</param>
    /// <param name="seen">When this replica first saw it.</param>
    /// <returns>The entry, or <see langword="null"/> when the name isn't an entry's.</returns>
    public static RevocationEntry? FromName(string fileName, DateTimeOffset seen)
    {
        if (!fileName.StartsWith(Prefix, StringComparison.Ordinal) || !fileName.EndsWith(Extension, StringComparison.Ordinal)
            || fileName.Length <= Prefix.Length + Extension.Length)
        {
            return null;
        }

        string body = fileName[Prefix.Length..^Extension.Length];
        if (body.StartsWith(BeforePrefix, StringComparison.Ordinal))
        {
            string ticks = body[BeforePrefix.Length..];
            return ticks.Length > 0 && ticks.All(char.IsAsciiDigit)
                && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out long utcTicks) && utcTicks <= DateTimeOffset.MaxValue.UtcTicks
                && new DateTimeOffset(utcTicks, TimeSpan.Zero) is var before
                ? new RevocationEntry(fileName, null, before, Serialize(writer => writer.WriteString("before", Utc(before)), seen))
                : null;
        }

        return Guid.TryParseExact(body, "N", out Guid key)
            ? new RevocationEntry(fileName, key, null, Serialize(writer => writer.WriteString("key", key.ToString("D")), seen))
            : null;
    }

    /// <summary>Parses an entry's content.</summary>
    /// <returns>The entry it describes, under its canonical name, or <see langword="null"/> when the content isn't one.</returns>
    public static RevocationEntry? ParseContent(byte[] content)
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
                    ? new RevocationEntry(KeyFileName(id), id, null, content)
                    : null;
            }

            return fields.TryGetValue("before", out JsonElement before) && ParseUtc(before) is { } date
                ? new RevocationEntry(BeforeFileName(date), null, date, content)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            // Malformed JSON, or strings that can't be decoded (invalid UTF-8, a lone surrogate): damaged content, not a
            // failure of the read.
            return null;
        }
    }

    private static string KeyFileName(Guid key) => $"{Prefix}{key:N}{Extension}";

    private static string BeforeFileName(DateTimeOffset before) => string.Create(CultureInfo.InvariantCulture, $"{Prefix}{BeforePrefix}{before.UtcTicks}{Extension}");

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
