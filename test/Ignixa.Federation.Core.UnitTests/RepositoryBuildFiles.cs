namespace Ignixa.Federation.Core.UnitTests;

// The build files that decide what a production host can reference: every project, .props and .targets file in the
// repository, at any depth, except those under test/ (test projects reference what they test) and build output. So the
// root build files (Directory.Build.props and .targets, Directory.Packages.props) and any file they could import, at the
// root or in a directory such as eng/ or build/, are read wherever they sit. Read as files, never evaluated by MSBuild.
// Shared by the isolation tests (EvidenceBlobIsolationTests, PlacementSqlIsolationTests), which each exempt only their
// own project's exact path.
internal static class RepositoryBuildFiles
{
    private static readonly string[] Patterns = ["*.*proj", "*.props", "*.targets"];

    // Build and test output, and source-control and editor state: never a build file a project declares.
    private static readonly string[] ExcludedDirectories = ["bin", "obj", "TestResults", ".git", ".vs", ".vscode", ".idea"];

    internal static IEnumerable<string> Production(string root) =>
        Patterns.SelectMany(pattern => Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
            .Where(path => !IsExcluded(root, path))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    // The repository path of a project file, for exempting exactly that one file.
    internal static string ProjectPath(string root, string project) => Path.Combine(root, "src", project, project + ".csproj");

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

    // test/ holds the test projects. bin/, obj/ and TestResults/ hold build and test output, such as restore's generated
    // .props and .targets, not files a project declares; .git, .vs, .vscode and .idea are source-control and editor state.
    // Each is excluded by its exact name only: any other directory, a dot-prefixed one such as .build/ or .github/
    // included, is read, since a build file there could be imported.
    private static bool IsExcluded(string root, string path)
    {
        string[] segments = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string[] directories = segments[..^1];
        return (directories.Length > 0 && directories[0] == "test")
            || directories.Any(segment => ExcludedDirectories.Contains(segment, StringComparer.Ordinal));
    }
}
