using System.Text.RegularExpressions;
using System.Xml.Linq;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests;

// Addendum 11, T2: no production host can register the Azure Blob evidence writer until the production erasure profile
// exists (#157). The writer is reachable only from its Azurite test project, so these checks read the source tree
// instead of referencing it: a reference from here would pull the Azure SDK into Core's tests and is exactly what the
// first check forbids of production projects.
public sealed partial class EvidenceBlobIsolationTests
{
    private const string BlobProject = "Ignixa.Federation.Evidence.Blob";

    [Fact]
    public void NoSourceOrSampleProject_ReferencesTheBlobEvidenceWriter()
    {
        string root = RepositoryRoot();
        string[] referencing = ProjectFiles(Path.Combine(root, "src"))
            .Concat(ProjectFiles(Path.Combine(root, "samples")))
            .Where(path => Path.GetFileNameWithoutExtension(path) != BlobProject)
            .Where(path => File.ReadAllText(path).Contains(BlobProject, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(root, path))
            .ToArray();

        referencing.ShouldBeEmpty();
    }

    // Loading the built assembly would tie this test to the solution's build order and configuration (Core's tests do not
    // build the writer), so the source is checked instead. File-scoped namespaces are enforced in the build, so every
    // top-level declaration starts at column 0, and only a top-level public type can be exported.
    [Fact]
    public void TheBlobEvidenceWriter_ExportsNoType_AndBefriendsOnlyItsTestProject()
    {
        string project = Path.Combine(RepositoryRoot(), "src", BlobProject);
        string[] sources = Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutput(project, path))
            .ToArray();
        sources.ShouldNotBeEmpty();

        sources.Where(path => TopLevelPublicDeclaration().IsMatch(File.ReadAllText(path)))
            .Select(Path.GetFileName)
            .ShouldBeEmpty();
        sources.Where(path => File.ReadAllText(path).Contains("InternalsVisibleTo", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ShouldBeEmpty();
        XDocument.Load(Path.Combine(project, BlobProject + ".csproj"))
            .Descendants("InternalsVisibleTo")
            .Select(friend => (string?)friend.Attribute("Include"))
            .ShouldBe(["Ignixa.Federation.Tests.EvidenceBlob"]);
    }

    private static IEnumerable<string> ProjectFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.*proj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(directory, "*.props", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(directory, "*.targets", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(directory, path));

    // obj/ holds generated sources, among them the friend-assembly attribute the project file declares.
    private static bool IsBuildOutput(string directory, string path) =>
        Path.GetRelativePath(directory, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment is "bin" or "obj");

    private static string RepositoryRoot()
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

    [GeneratedRegex(@"^public\s", RegexOptions.Multiline)]
    private static partial Regex TopLevelPublicDeclaration();
}
