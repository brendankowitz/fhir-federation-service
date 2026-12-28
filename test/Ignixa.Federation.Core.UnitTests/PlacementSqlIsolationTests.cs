using System.Xml.Linq;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests;

// The SQL placement provider stays out of every host until its write gate opens (A3.4): no project, .props or .targets
// file anywhere in the repository outside test/ (RepositoryBuildFiles: the root build files and anything they could
// import included), but the provider's own project file at its exact path, may reference
// Ignixa.Federation.Placement.Sql, by name or by a wildcard that could match it, so no host can register or reach it.
// Modelled on EvidenceBlobIsolationTests and sharing its file set: it reads the source tree's build files instead of
// referencing the provider, which would be exactly the reference it forbids, without evaluating MSBuild, so a reference
// spelled through a property is out of its reach. The solution file is not a build file: it lists the provider as a
// project of the repository, which gives no host a reference to it.
public sealed class PlacementSqlIsolationTests
{
    private const string ProviderProject = "Ignixa.Federation.Placement.Sql";

    // Every element that can bring an assembly into a build: a project, an assembly or a package reference.
    private static readonly string[] ReferenceElements = ["ProjectReference", "Reference", "PackageReference"];

    [Fact]
    public void NoBuildFileOutsideTheTests_ReferencesThePlacementSqlProviderByName()
    {
        string root = RepositoryBuildFiles.RepositoryRoot();
        string[] referencing = RepositoryBuildFiles.Production(root)
            .Where(path => !string.Equals(path, RepositoryBuildFiles.ProjectPath(ProviderProject), StringComparison.Ordinal))
            .Where(path => File.ReadAllText(RepositoryBuildFiles.FullPath(root, path)).Contains(ProviderProject, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        referencing.ShouldBeEmpty("the SQL placement provider must stay out of every host until its write gate opens");
    }

    // A wildcard reference names no project, so the check above could not see it reach the provider.
    [Fact]
    public void NoBuildFileOutsideTheTests_ReferencesAnyAssemblyByWildcard()
    {
        string root = RepositoryBuildFiles.RepositoryRoot();
        string[] wildcards = RepositoryBuildFiles.Production(root)
            .Where(path => !string.Equals(path, RepositoryBuildFiles.ProjectPath(ProviderProject), StringComparison.Ordinal))
            .SelectMany(path => XDocument.Load(RepositoryBuildFiles.FullPath(root, path)).Descendants()
                .Where(element => ReferenceElements.Contains(element.Name.LocalName, StringComparer.Ordinal))
                .Select(reference => (string?)reference.Attribute("Include") ?? string.Empty)
                .Where(include => include.AsSpan().IndexOfAny('*', '?') >= 0)
                .Select(include => $"{path}: {include}"))
            .ToArray();

        wildcards.ShouldBeEmpty("a wildcard reference could reach the SQL placement provider");
    }

    // A test project references what it tests, so a host referencing or importing anything under test/ reaches the
    // provider transitively, which neither check above would see (Copilot on #197).
    [Fact]
    public void NoBuildFileOutsideTheTests_ReferencesOrImportsAnythingUnderTest() =>
        RepositoryBuildFiles.ReferencesIntoTests(RepositoryBuildFiles.RepositoryRoot())
            .ShouldBeEmpty("a test project references the SQL placement provider, so referencing one reaches it");
}
