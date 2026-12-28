using System.Xml.Linq;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests;

// Addendum 11, T2: no production host can register the Azure Blob evidence writer until the production erasure profile
// exists (#157). The writer is reachable only from its Azurite test project, so these checks read the source tree
// instead of referencing it: a reference from here would pull the Azure SDK into Core's tests and is exactly what the
// first check forbids of production projects. They read build files as text, without evaluating MSBuild, so a reference
// spelled through a property is out of their reach. That the writer exports no type and befriends only its test project
// is checked on the built assembly, by BlobEvidenceWriterAssemblyTests in the Blob test project, not here.
public sealed class EvidenceBlobIsolationTests
{
    private const string BlobProject = "Ignixa.Federation.Evidence.Blob";

    // The root build files apply to every project, so a reference there would reach every host.
    private static readonly string[] RootBuildFiles = ["Directory.Build.props", "Directory.Build.targets"];

    [Fact]
    public void NoSourceSampleOrRootBuildFile_ReferencesTheBlobEvidenceWriter()
    {
        string root = RepositoryRoot();
        string[] referencing = ProductionBuildFiles(root)
            .Where(path => Path.GetFileNameWithoutExtension(path) != BlobProject)
            .Where(path => File.ReadAllText(path).Contains(BlobProject, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(root, path))
            .ToArray();

        referencing.ShouldBeEmpty();
    }

    // A wildcard reference names no project, so the check above could not see it reach the writer.
    [Fact]
    public void NoSourceSampleOrRootBuildFile_ReferencesProjectsByWildcard()
    {
        string root = RepositoryRoot();
        string[] wildcards = ProductionBuildFiles(root)
            .SelectMany(path => XDocument.Load(path).Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Select(reference => (string?)reference.Attribute("Include") ?? string.Empty)
                .Where(include => include.AsSpan().IndexOfAny('*', '?') >= 0)
                .Select(include => $"{Path.GetRelativePath(root, path)}: {include}"))
            .ToArray();

        wildcards.ShouldBeEmpty();
    }

    private static IEnumerable<string> ProductionBuildFiles(string root) =>
        ProjectFiles(Path.Combine(root, "src"))
            .Concat(ProjectFiles(Path.Combine(root, "samples")))
            .Concat(RootBuildFiles.Select(name => Path.Combine(root, name)).Where(File.Exists));

    private static IEnumerable<string> ProjectFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.*proj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(directory, "*.props", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(directory, "*.targets", SearchOption.AllDirectories))
            .Where(path => !IsBuildOutput(directory, path));

    // bin/ and obj/ hold build output, such as restore's generated .props and .targets, not files the project declares.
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
}
