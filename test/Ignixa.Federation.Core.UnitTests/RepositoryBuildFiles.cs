namespace Ignixa.Federation.Core.UnitTests;

// The build files that decide what a production host can reference: every project, .props and .targets file under src/
// and samples/, and the root build files, which apply to every project. Read as files, never evaluated by MSBuild. Shared
// by the isolation tests (EvidenceBlobIsolationTests, PlacementSqlIsolationTests).
internal static class RepositoryBuildFiles
{
    // The root build files apply to every project, so a reference there would reach every host.
    private static readonly string[] RootBuildFiles = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"];

    internal static IEnumerable<string> Production(string root) =>
        ProjectFiles(Path.Combine(root, "src"))
            .Concat(ProjectFiles(Path.Combine(root, "samples")))
            .Concat(RootBuildFiles.Select(name => Path.Combine(root, name)).Where(File.Exists));

    internal static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Ignixa.Federation.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new FileNotFoundException($"Ignixa.Federation.slnx was not found above {AppContext.BaseDirectory}.");
    }

    private static IEnumerable<string> ProjectFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.*proj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(directory, "*.props", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(directory, "*.targets", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(directory, path));

    // bin/ and obj/ hold build output, such as restore's generated .props and .targets, not files the project declares.
    private static bool IsBuildOutput(string directory, string path) =>
        Path.GetRelativePath(directory, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment is "bin" or "obj");
}
