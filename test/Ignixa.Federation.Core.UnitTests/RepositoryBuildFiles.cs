using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Ignixa.Federation.Core.UnitTests;

// The build files that decide what a production host can reference: every project, .props and .targets file in the
// repository, at any depth, except those under test/ (test projects reference what they test) and build output. So the
// root build files (Directory.Build.props and .targets, Directory.Packages.props) and any file they could import, at the
// root or in a directory such as eng/ or build/, are read wherever they sit. Read as files, never evaluated by MSBuild.
// Shared by the isolation tests (EvidenceBlobIsolationTests, PlacementSqlIsolationTests), which each exempt only their
// own project's exact path, and which both refuse any of these files referencing or importing anything under test/
// (ReferencesIntoTests): a test project references what it tests, so reaching one reaches the provider.
internal static partial class RepositoryBuildFiles
{
    private static readonly string[] Patterns = ["*.*proj", "*.props", "*.targets"];

    // Build and test output, and source-control and editor state: never a build file a project declares.
    private static readonly string[] ExcludedDirectories = ["bin", "obj", "TestResults", ".git", ".vs", ".vscode", ".idea"];

    // Each file's repository path: relative to the root, '/'-separated, compared ordinally, since two paths that differ
    // only in case are two files on a case-sensitive file system. The patterns cannot overlap (a name ends in "proj",
    // ".props" or ".targets", never two of them), so no file is listed twice and none needs removing as a duplicate.
    internal static IEnumerable<string> Production(string root) =>
        Patterns.SelectMany(pattern => Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
            .Select(path => RepositoryPath(root, path))
            .Where(path => !IsExcluded(path));

    // The repository path of a project file under src/, for exempting exactly that one file by ordinal comparison.
    internal static string ProjectPath(string project) => $"src/{project}/{project}.csproj";

    internal static string FullPath(string root, string repositoryPath) => Path.GetFullPath(Path.Combine(root, repositoryPath));

    // Every path reference in a production build file that reaches under test/, as "file: value". Since test projects
    // reference what they test, a host referencing one reaches the provider transitively, past both isolation checks.
    internal static IEnumerable<string> ReferencesIntoTests(string root) =>
        Production(root).SelectMany(path => PathReferences(XDocument.Load(FullPath(root, path)))
            .Where(value => ReachesTests(root, path, value))
            .Select(value => $"{path}: {value}"));

    // Whether a path reference written in the build file at repositoryPath can reach under test/. The path is resolved
    // against that file's directory, '\' or '/' alike, through $(MSBuildThisFileDirectory) (and, in a project file,
    // $(MSBuildProjectDirectory), which in an imported file names the importing project instead). A wildcard reaches
    // test/ when the fixed directories before it are test/, inside it, or the root, where one wildcard segment matches
    // test. Any other property is not evaluated: such a path reaches test/ if "test" stands as a segment of its text, or
    // right after a property, and is otherwise out of reach, the documented limit. "test" is compared ignoring case, so
    // a spelling that resolves only on a case-insensitive file system is refused too. A path outside the repository
    // reaches nothing of it.
    internal static bool ReachesTests(string root, string repositoryPath, string value)
    {
        string path = value.Replace('\\', '/');
        string[] ownDirectory = repositoryPath.EndsWith("proj", StringComparison.Ordinal)
            ? ["$(MSBuildThisFileDirectory)", "$(MSBuildProjectDirectory)"]
            : ["$(MSBuildThisFileDirectory)"];
        if (ownDirectory.FirstOrDefault(property => path.StartsWith(property, StringComparison.OrdinalIgnoreCase)) is { } prefix)
        {
            path = path[prefix.Length..].TrimStart('/');
        }

        if (path.Contains("$(", StringComparison.Ordinal) || path.Contains("@(", StringComparison.Ordinal) || path.Contains("%(", StringComparison.Ordinal))
        {
            return UnresolvedTestSegment().IsMatch(path);
        }

        string[] segments = path.Split('/');
        int wildcard = Array.FindIndex(segments, segment => segment.AsSpan().IndexOfAny('*', '?') >= 0);
        string fixedDirectories = string.Join('/', wildcard < 0 ? segments : segments[..wildcard]);
        string directory = Path.GetDirectoryName(FullPath(root, repositoryPath))!;
        string resolved = RepositoryPath(root, Path.GetFullPath(Path.Combine(directory, fixedDirectories)));
        if (resolved == ".." || resolved.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(resolved))
        {
            return false;
        }

        return string.Equals(resolved.Split('/')[0], "test", StringComparison.OrdinalIgnoreCase) || (wildcard >= 0 && resolved == ".");
    }

    // Every path a build file can bring in by: a ProjectReference or Reference Include, an Import Project, and a
    // Reference's HintPath, each ';'-separated value apart.
    internal static IEnumerable<string> PathReferences(XDocument file) =>
        file.Descendants()
            .Select(element => element.Name.LocalName switch
            {
                "ProjectReference" or "Reference" => (string?)element.Attribute("Include"),
                "Import" => (string?)element.Attribute("Project"),
                "HintPath" => element.Value,
                _ => null,
            })
            .SelectMany(value => (value ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    [GeneratedRegex(@"(^|[/)])test(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnresolvedTestSegment();

    private static string RepositoryPath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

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
    private static bool IsExcluded(string repositoryPath)
    {
        string[] segments = repositoryPath.Split('/');
        string[] directories = segments[..^1];
        return (directories.Length > 0 && directories[0] == "test")
            || directories.Any(segment => ExcludedDirectories.Contains(segment, StringComparer.Ordinal));
    }
}
