using System.Xml.Linq;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests;

// Addendum 11, T2: no production host can register the Azure Blob evidence writer until the production erasure profile
// exists (#157). The writer is reachable only from its Azurite test project, so these checks read the source tree
// instead of referencing it: a reference from here would pull the Azure SDK into Core's tests and is exactly what the
// first check forbids of production projects. They read build files as text, without evaluating MSBuild, so a reference
// spelled through a property is out of their reach. The files are every project, .props and .targets file in the
// repository outside test/ (RepositoryBuildFiles), so a root file any project could import is read too; only the
// writer's own project file, at its exact path, is exempt. That the writer exports no type and befriends only its test project
// is checked on the built assembly, by BlobEvidenceWriterAssemblyTests in the Blob test project, not here.
public sealed class EvidenceBlobIsolationTests
{
    private const string BlobProject = "Ignixa.Federation.Evidence.Blob";

    [Fact]
    public void NoSourceSampleOrRootBuildFile_ReferencesTheBlobEvidenceWriter()
    {
        string root = RepositoryBuildFiles.RepositoryRoot();
        string[] referencing = RepositoryBuildFiles.Production(root)
            .Where(path => !string.Equals(path, RepositoryBuildFiles.ProjectPath(BlobProject), StringComparison.Ordinal))
            .Where(path => File.ReadAllText(RepositoryBuildFiles.FullPath(root, path)).Contains(BlobProject, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        referencing.ShouldBeEmpty();
    }

    // A wildcard reference names no project, so the check above could not see it reach the writer.
    [Fact]
    public void NoSourceSampleOrRootBuildFile_ReferencesProjectsByWildcard()
    {
        string root = RepositoryBuildFiles.RepositoryRoot();
        string[] wildcards = RepositoryBuildFiles.Production(root)
            .SelectMany(path => XDocument.Load(RepositoryBuildFiles.FullPath(root, path)).Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Select(reference => (string?)reference.Attribute("Include") ?? string.Empty)
                .Where(include => include.AsSpan().IndexOfAny('*', '?') >= 0)
                .Select(include => $"{path}: {include}"))
            .ToArray();

        wildcards.ShouldBeEmpty();
    }

    // A test project references what it tests, so a host referencing or importing anything under test/ reaches the
    // writer transitively, which neither check above would see (Copilot on #197).
    [Fact]
    public void NoSourceSampleOrRootBuildFile_ReferencesOrImportsAnythingUnderTest() =>
        RepositoryBuildFiles.ReferencesIntoTests(RepositoryBuildFiles.RepositoryRoot()).ShouldBeEmpty();
}
