using System.Globalization;
using System.Text;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>Where the revocation record sits relative to the key ring (design §7.4.1, #134).</summary>
internal enum RevocationRecordPlacement
{
    /// <summary>The record's marker has no id yet, so it can't be placed; the record isn't provisioned either.</summary>
    Unknown,

    /// <summary>
    /// The ring isn't provisioned (an empty mountpoint, say), so what it really holds can't be judged yet; placed once it is.
    /// </summary>
    RingNotProvisioned,

    /// <summary>On different storage from the ring, as far as this host can tell.</summary>
    Separate,

    /// <summary>On the ring's storage: allowed, but restoring that whole share also rolls the record back.</summary>
    SameShare,

    /// <summary>The ring directory itself, or inside it: the ring's backups would hold the record.</summary>
    InsideRing,
}

/// <summary>
/// Judges the record's directory against the ring's. "Inside" is proved by comparing the two paths once every link in
/// them is resolved, however deep the record sits; the record's marker id is also searched for in the ring, which catches
/// what paths can't show, such as a bind mount of a directory inside the ring. "Same share" compares the storage each
/// path really lives on. Nothing is judged while the ring isn't provisioned: an empty mountpoint holds nothing.
/// </summary>
internal static class ContinuationKeyRingPlacement
{
    // The marker search only looks for aliases (a bind mount); containment itself is proved on paths, without a bound.
    // The ring is a flat directory of key files, so the search is bounded and a ring holding something large can't stall
    // startup. Links and junctions under the ring aren't followed: a backup normally stores a link, not what it leads to.
    private const int MaxSearchDepth = 8;
    private const int MaxMarkersExamined = 100;

    // As Linux's own limit on links followed while resolving one path.
    private const int MaxLinks = 40;

    private static readonly string[] NetworkFileSystems = ["cifs", "smb3", "smbfs", "nfs", "nfs4"];

    private static readonly System.Buffers.SearchValues<char> OctalDigits = System.Buffers.SearchValues.Create("01234567");

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Places the record relative to the ring.</summary>
    /// <param name="ring">The ring's configured directory.</param>
    /// <param name="record">The record's configured directory.</param>
    /// <returns>Where the record sits.</returns>
    /// <exception cref="IOException">A path or marker can't be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A marker can't be read.</exception>
    public static RevocationRecordPlacement Place(string ring, string record)
    {
        if (ContinuationRevocationRecord.MarkerId(record) is not { } id)
        {
            return RevocationRecordPlacement.Unknown;
        }

        if (!File.Exists(Path.Combine(ring, ContinuationKeyRingRepository.MarkerFileName)))
        {
            return RevocationRecordPlacement.RingNotProvisioned;
        }

        string realRing = RealPath(ring);
        string realRecord = RealPath(record);
        if (IsWithin(realRecord, realRing) || HoldsMarker(ring, id))
        {
            return RevocationRecordPlacement.InsideRing;
        }

        return OnSameStorage(realRing, realRecord) ? RevocationRecordPlacement.SameShare : RevocationRecordPlacement.Separate;
    }

    private static bool HoldsMarker(string ring, string id)
    {
        if (!Directory.Exists(ring))
        {
            return false;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = MaxSearchDepth,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
            MatchCasing = MatchCasing.PlatformDefault,
        };
        foreach (string marker in Directory.EnumerateFiles(ring, ContinuationRevocationRecord.MarkerFileName, options).Take(MaxMarkersExamined))
        {
            if (string.Equals(ContinuationRevocationRecord.MarkerId(Path.GetDirectoryName(marker)!), id, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Linux: the filesystem each path's mount comes from (its device, or for a network share, the share), from
    // /proc/self/mountinfo. Windows: the volume or UNC share root. Elsewhere, or when neither is available: the longest
    // mount point DriveInfo lists. A snapshot of one backing volume exposed as two shares can't be seen from here.
    private static bool OnSameStorage(string realRing, string realRecord)
    {
        if (OperatingSystem.IsLinux() && MountOf(realRing) is { } ringMount && MountOf(realRecord) is { } recordMount)
        {
            return ringMount.SameStorage(recordMount);
        }

        if (OperatingSystem.IsWindows())
        {
            return string.Equals(Path.GetPathRoot(realRing), Path.GetPathRoot(realRecord), StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(DriveRootOf(realRing), DriveRootOf(realRecord), PathComparison);
    }

    /// <summary>
    /// The absolute path with every symbolic link resolved, component by component. Components that don't exist are kept
    /// as they are.
    /// </summary>
    internal static string RealPath(string path)
    {
        string current = Path.GetPathRoot(path) ?? throw new IOException("The path has no root.");
        var pending = new Stack<string>(Segments(path[current.Length..]).Reverse());
        int links = 0;
        while (pending.TryPop(out string? segment))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            string candidate = Path.Combine(current, segment);
            string? target = new DirectoryInfo(candidate).LinkTarget;
            if (target is null)
            {
                current = candidate;
                continue;
            }

            if (++links > MaxLinks)
            {
                throw new IOException("Too many levels of symbolic links.");
            }

            // A relative target is resolved from the link's own directory; an absolute one starts again at its root.
            string relative = target;
            if (Path.IsPathRooted(target))
            {
                current = Path.GetPathRoot(target)!;
                relative = target[current.Length..];
            }

            foreach (string part in Segments(relative).Reverse())
            {
                pending.Push(part);
            }
        }

        return current;
    }

    private static string[] Segments(string relative) =>
        relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    private static bool IsWithin(string path, string directory)
    {
        string root = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
        return string.Equals(path, directory, PathComparison) || path.StartsWith(root, PathComparison);
    }

    private static string DriveRootOf(string realPath) =>
        DriveInfo.GetDrives().Select(d => d.RootDirectory.FullName).Where(root => IsWithin(realPath, root)).MaxBy(root => root.Length)
        ?? Path.GetPathRoot(realPath)!;

    // The mount holding the path: the longest mount point it falls under. Null when mountinfo can't be read.
    private static Mount? MountOf(string realPath)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines("/proc/self/mountinfo");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return lines.Select(Mount.Parse).OfType<Mount>().Where(m => IsWithin(realPath, m.Point)).MaxBy(m => m.Point.Length);
    }

    /// <summary>One line of <c>/proc/self/mountinfo</c>: the mount point, its device, filesystem type and source.</summary>
    private sealed record Mount(string Point, string Device, string Type, string Source)
    {
        // Fields: id, parent, major:minor, root, mount point, options, optional fields..., "-", type, source, options.
        public static Mount? Parse(string line)
        {
            string[] fields = line.Split(' ');
            int separator = Array.IndexOf(fields, "-");
            return separator > 4 && fields.Length > separator + 2
                ? new Mount(Unescape(fields[4]), fields[2], fields[separator + 1], Unescape(fields[separator + 2]))
                : null;
        }

        // One device is one filesystem, wherever it is mounted. Two mounts of one network share can carry different
        // devices, so for those the share itself is compared: an SMB share by its //server/share root.
        public bool SameStorage(Mount other) =>
            Device == other.Device
            || (string.Equals(Type, other.Type, StringComparison.Ordinal) && NetworkFileSystems.Contains(Type)
                && string.Equals(ShareRoot(), other.ShareRoot(), StringComparison.OrdinalIgnoreCase));

        private string ShareRoot() =>
            Source.StartsWith("//", StringComparison.Ordinal) && Source[2..].Split('/') is [var server, var share, ..]
                ? $"//{server}/{share}"
                : Source;

        // The kernel escapes space, tab, newline and backslash as three octal digits.
        private static string Unescape(string field)
        {
            if (!field.Contains('\\', StringComparison.Ordinal))
            {
                return field;
            }

            var text = new StringBuilder(field.Length);
            for (int i = 0; i < field.Length; i++)
            {
                if (field[i] == '\\' && i + 3 < field.Length && !field.AsSpan(i + 1, 3).ContainsAnyExcept(OctalDigits))
                {
                    text.Append((char)Convert.ToInt32(field.Substring(i + 1, 3), 8));
                    i += 3;
                }
                else
                {
                    text.Append(field[i]);
                }
            }

            return text.ToString();
        }
    }
}
