using System.Xml.Linq;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests;

// The rule both isolation tests rely on to refuse a production build file that reaches under test/ (Copilot on #197): a
// host referencing a test project reaches what that project references, the providers included. Pure: the root is never
// read, so these cases run against a root that does not exist.
public sealed class RepositoryBuildFilesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "no-such-repository");

    public static TheoryData<string, string, bool> References => new()
    {
        { "src/Host/Host.csproj", "../../test/X/X.csproj", true },
        { "src/Host/Host.csproj", @"..\..\test\X\X.csproj", true },
        { "src/Host/Host.csproj", "../../Test/X/X.csproj", true },
        { "src/Host/Host.csproj", "$(MSBuildThisFileDirectory)../../test/X/X.csproj", true },
        { "src/Host/Host.csproj", @"$(MSBuildProjectDirectory)\..\..\test\X.props", true },
        { "src/Host/Host.csproj", "../../test/**/*.csproj", true },
        { "src/Host/Host.csproj", "../../**/*.csproj", true },
        { "src/Host/Host.csproj", "../../*/X/X.csproj", true },
        { "src/Host/Host.csproj", "../../t?st/X/X.csproj", true },
        { "src/Host/Host.csproj", "$(RepoRoot)test/X/X.props", true },
        { "src/Host/Host.csproj", "$(RepoRoot)/test/X/X.props", true },
        { "Directory.Build.targets", "test/HostReferences.props", true },
        { "Directory.Build.targets", "./test/HostReferences.props", true },
        { "eng/Build.props", "../test/HostReferences.props", true },
        { "src/Host/Host.csproj", "../Other/Other.csproj", false },
        { "src/Host/Host.csproj", "../*/Other.csproj", false },
        { "src/Host/Host.csproj", "../../tests/X/X.csproj", false },
        { "src/Host/Host.csproj", "../../samples/X/X.csproj", false },
        { "src/Host/Host.csproj", "../../../elsewhere/test/X.csproj", false },
        { "src/Host/Host.csproj", "System.Data", false },
        { "src/Host/Host.csproj", "$(RepoRoot)src/X/X.csproj", false },
    };

    [Theory]
    [MemberData(nameof(References))]
    public void ReachesTests_ResolvesRelativeAndWildcardPathsAgainstTheReferencingFile(string file, string value, bool reaches)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(value);
        RepositoryBuildFiles.ReachesTests(Root, file, value).ShouldBe(reaches);
    }

    [Fact]
    public void PathReferences_ReadsEveryProjectReferenceImportAndReferenceHintPath_EachListedValueApart()
    {
        XDocument project = XDocument.Parse(
            """
            <Project>
              <Import Project="../a.props" />
              <ItemGroup>
                <ProjectReference Include="../b/b.csproj;../c/c.csproj" />
                <Reference Include="d">
                  <HintPath>../d/d.dll</HintPath>
                </Reference>
                <PackageReference Include="e" />
                <Compile Include="f.cs" />
              </ItemGroup>
            </Project>
            """);

        RepositoryBuildFiles.PathReferences(project).ShouldBe(["../a.props", "../b/b.csproj", "../c/c.csproj", "d", "../d/d.dll"], ignoreOrder: true);
    }
}
