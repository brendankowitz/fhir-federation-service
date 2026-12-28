namespace Ignixa.Federation.Api.Continuations;

/// <summary>Where the revocation record sits relative to the key ring (design §7.4.1, #134).</summary>
internal enum RevocationRecordPlacement
{
    /// <summary>On a different mount from the ring: a restore of the ring's share leaves the record alone.</summary>
    Separate,

    /// <summary>On the ring's mount: allowed, but a restore of that whole share also rolls the record back.</summary>
    SameShare,

    /// <summary>The ring directory itself, or inside it once links are resolved: the ring's backups would hold it.</summary>
    InsideRing,
}

/// <summary>
/// Judges the record's directory against the ring's where both really are, after resolving every symbolic link in either
/// path as the system would (a <c>..</c> after a link climbs out of the link's target, not out of the link).
/// </summary>
internal static class ContinuationKeyRingPlacement
{
    // As Linux's own limit on links followed while resolving one path.
    private const int MaxLinks = 40;

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Places the record relative to the ring.</summary>
    /// <param name="ring">The ring's configured directory.</param>
    /// <param name="record">The record's configured directory.</param>
    /// <returns>Where the record sits.</returns>
    /// <exception cref="IOException">A path can't be resolved, for example through a loop of links.</exception>
    public static RevocationRecordPlacement Place(string ring, string record)
    {
        string realRing = RealPath(ring);
        string realRecord = RealPath(record);
        if (IsWithin(realRecord, realRing))
        {
            return RevocationRecordPlacement.InsideRing;
        }

        return string.Equals(MountOf(realRing), MountOf(realRecord), PathComparison) ? RevocationRecordPlacement.SameShare : RevocationRecordPlacement.Separate;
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

    // The longest mount point holding the path, as the system lists them; a path under none (a UNC share on Windows) is
    // judged by its own root.
    private static string MountOf(string realPath) =>
        DriveInfo.GetDrives().Select(d => d.RootDirectory.FullName).Where(root => IsWithin(realPath, root)).MaxBy(root => root.Length)
        ?? Path.GetPathRoot(realPath)!;
}
