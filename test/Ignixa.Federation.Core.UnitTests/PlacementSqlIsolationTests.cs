using System.Xml.Linq;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests;

// The SQL placement provider stays out of every host until its write gate opens (A3.4): no project or other build file
// under src/ or samples/ but the provider's own, and no root build file, may reference Ignixa.Federation.Placement.Sql,
// by name or by a wildcard that could match it, so no host can register or reach it. Modelled on
// EvidenceBlobIsolationTests and sharing its file set (RepositoryBuildFiles): it reads the source tree's build files
// instead of referencing the provider, which would be exactly the reference it forbids, without evaluating MSBuild, so a
// reference spelled through a property is out of its reach. The solution file is not a build file: it lists the provider
// as a project of the repository, which gives no host a reference to it.
public sealed class PlacementSqlIsolationTests
{
    private const string ProviderProject = "Ignixa.Federation.Placement.Sql";

    // Every element that can bring an assembly into a build: a project, an assembly or a package reference.
    private static readonly string[] ReferenceElements = ["ProjectReference", "Reference", "PackageReference"];

    [Fact]
    public void NoSourceSampleOrRootBuildFile_ReferencesThePlacementSqlProviderByName()
    {
        string root = RepositoryBuildFiles.RepositoryRoot();
        string[] referencing = RepositoryBuildFiles.Production(root)
            .Where(path => Path.GetFileNameWithoutExtension(path) != ProviderProject)
            .Where(path => File.ReadAllText(path).Contains(ProviderProject, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(root, path))
            .ToArray();

        referencing.ShouldBeEmpty("the SQL placement provider must stay out of every host until its write gate opens");
    }

    // A wildcard reference names no project, so the check above could not see it reach the provider.
    [Fact]
    public void NoSourceSampleOrRootBuildFile_ReferencesAnyAssemblyByWildcard()
    {
        string root = RepositoryBuildFiles.RepositoryRoot();
        string[] wildcards = RepositoryBuildFiles.Production(root)
            .Where(path => Path.GetFileNameWithoutExtension(path) != ProviderProject)
            .SelectMany(path => XDocument.Load(path).Descendants()
                .Where(element => ReferenceElements.Contains(element.Name.LocalName, StringComparer.Ordinal))
                .Select(reference => (string?)reference.Attribute("Include") ?? string.Empty)
                .Where(include => include.AsSpan().IndexOfAny('*', '?') >= 0)
                .Select(include => $"{Path.GetRelativePath(root, path)}: {include}"))
            .ToArray();

        wildcards.ShouldBeEmpty("a wildcard reference could reach the SQL placement provider");
    }
}
