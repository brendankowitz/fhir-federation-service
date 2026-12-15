using System.Reflection;
using System.Text.RegularExpressions;
using Ignixa.Federation.Core.Diagnostics;
using Ignixa.Federation.Shards.Probes;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration;

/// <summary>
/// The release version has one source, <c>Directory.Build.props</c>. Every shipped assembly and the telemetry it emits
/// report it, and it is the CHANGELOG's latest release, so a version bump without a CHANGELOG entry (or the reverse)
/// fails here. The release image workflow holds the image tag to the same property.
/// </summary>
public sealed partial class ReleaseVersionTests
{
    public static TheoryData<string> ShippedAssemblies => new()
    {
        typeof(FederationTelemetry).Assembly.GetName().Name!,
        typeof(StrictHandlingProbeResult).Assembly.GetName().Name!,
        typeof(Program).Assembly.GetName().Name!,
    };

    [Theory]
    [MemberData(nameof(ShippedAssemblies))]
    public void EveryShippedAssembly_ReportsTheChangelogsLatestRelease(string assemblyName)
    {
        Assembly assembly = Assembly.Load(assemblyName);

        Release(InformationalVersion(assembly)).ShouldBe(LatestChangelogRelease(), assemblyName);
        assembly.GetName().Version.ShouldBe(new Version(LatestChangelogRelease().Split('-')[0] + ".0"), assemblyName);
    }

    [Fact]
    public void Telemetry_ReportsTheCoreAssemblysVersion()
    {
        string expected = InformationalVersion(typeof(FederationTelemetry).Assembly);

        FederationTelemetry.ActivitySource.Version.ShouldBe(expected);
        FederationTelemetry.Meter.Version.ShouldBe(expected);
    }

    private static string InformationalVersion(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().ShouldNotBeNull().InformationalVersion;

    // The informational version may carry build metadata (+<commit>); the release is what precedes it.
    private static string Release(string informationalVersion) => informationalVersion.Split('+')[0];

    // The first "## [x.y.z]" heading; an "## [Unreleased]" section above it is not a release.
    private static string LatestChangelogRelease()
    {
        string changelog = File.ReadAllText(Path.Combine(RepositoryRoot(), "CHANGELOG.md"));
        Match release = ReleaseHeading().Match(changelog);
        release.Success.ShouldBeTrue("CHANGELOG.md names no release");
        return release.Groups["version"].Value;
    }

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

    [GeneratedRegex(@"^## \[(?<version>\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)\]", RegexOptions.Multiline)]
    private static partial Regex ReleaseHeading();
}
