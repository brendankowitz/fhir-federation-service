using System.Reflection;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;
using Shouldly;

namespace Ignixa.Federation.Shards.UnitTests.Http;

/// <summary>
/// The registry canonicalises every base and link base alias, and <see cref="LinkResolver"/> must read every canonical
/// spelling back as an origin: a form that the registry accepts but the resolver cannot parse would silently drop an
/// alias, or let an alias path stand in for the configured base path.
/// </summary>
public sealed class LinkResolverCanonicalOriginTests
{
    private const string OtherBase = "https://primary.example/fhir";
    private const string OtherAlias = "https://secondary.example/legacy";

    /// <summary>The spellings the registry accepts (mirrors the registry's own canonical-form cases), with their canonical text.</summary>
    public static TheoryData<string, string> AcceptedForms => new()
    {
        { "https://East.Example:443/fhir/", "https://east.example/fhir" },
        { "HTTPS://east.example/Fhir/R4", "https://east.example/Fhir/R4" },
        { "https://east.example", "https://east.example" },
        { "https://east.example/", "https://east.example" },
        { "https://east.example:8443/fhir", "https://east.example:8443/fhir" },
        { "https://east.example:65535/fhir", "https://east.example:65535/fhir" },
        { "https://east.example:1/fhir", "https://east.example:1/fhir" },
        { "https://[::1]:443/fhir", "https://[::1]/fhir" },
        { "https://[::1]:8443/fhir", "https://[::1]:8443/fhir" },
        { "https://[2001:DB8::1]/fhir", "https://[2001:db8::1]/fhir" },
        { "https://192.0.2.10:8443/fhir", "https://192.0.2.10:8443/fhir" },
        { "https://b\u00fccher.example/fhir", "https://xn--bcher-kva.example/fhir" },
        { "https://B\u00dcCHER.example:8443/fhir", "https://xn--bcher-kva.example:8443/fhir" },
        { "https://east.example/a%20b", "https://east.example/a%20b" },
        { "https://east.example/a%2fb", "https://east.example/a%2Fb" },
        { "https://east.example/a%abb", "https://east.example/a%ABb" },
        { "https://east.example/a%2f", "https://east.example/a%2F" },
    };

    [Theory]
    [MemberData(nameof(AcceptedForms))]
    public void AcceptedBase_IsTheOriginOfItsOwnTypedSearchAndOfItsAlias(string configured, string canonical)
    {
        ArgumentNullException.ThrowIfNull(canonical);
        LinkResolver resolver = new(Shard(configured, OtherAlias));

        AssertContinues(resolver, canonical);
        AssertContinues(resolver, OtherAlias);
        AssertScopedTo(resolver, canonical);
        AssertScopedTo(resolver, OtherAlias);
        AssertPathAbsoluteIsTheBasePath(resolver, canonical);
    }

    [Theory]
    [MemberData(nameof(AcceptedForms))]
    public void AcceptedAlias_IsAnOriginAndNeverBecomesTheBase(string configured, string canonical)
    {
        ArgumentNullException.ThrowIfNull(canonical);
        LinkResolver resolver = new(Shard(OtherBase, configured));

        AssertContinues(resolver, canonical);
        AssertContinues(resolver, OtherBase);
        AssertScopedTo(resolver, canonical);
        AssertScopedTo(resolver, OtherBase);

        // A path-absolute or relative link is read against the base, so it must still be the base and not the alias.
        AssertPathAbsoluteIsTheBasePath(resolver, OtherBase);
    }

    [Fact]
    public void ConstructorRefusesACanonicalEntryThatIsNotAnOrigin_NamingTheShardAndNeverDroppingIt()
    {
        ShardDescriptor valid = Shard(OtherBase, OtherAlias);

        ShardDescriptor badAlias = Rebuild(valid, valid.CanonicalBaseUrl, ["https://secondary.example:0/legacy"]);
        InvalidOperationException alias = Should.Throw<InvalidOperationException>(() => new LinkResolver(badAlias));
        alias.Message.ShouldContain("east");

        // A bad base must not let the alias be taken as the base.
        ShardDescriptor badBase = Rebuild(valid, "https://primary.example:0/fhir", valid.CanonicalLinkBaseAliases);
        InvalidOperationException baseFailure = Should.Throw<InvalidOperationException>(() => new LinkResolver(badBase));
        baseFailure.Message.ShouldContain("east");
    }

    private static void AssertContinues(LinkResolver resolver, string canonical)
    {
        resolver.QueryOf(ResourceType.Parse("Patient"), canonical + "/Patient?name=Sarah").ShouldBe("name=Sarah");
    }

    private static void AssertScopedTo(LinkResolver resolver, string canonical)
    {
        ResourceType patient = ResourceType.Parse("Patient");
        resolver.QueryOf(patient, canonical + "/Observation?name=Sarah").ShouldBeNull();
        resolver.QueryOf(patient, canonical + "/Patient/x?name=Sarah").ShouldBeNull();
        resolver.QueryOf(patient, canonical + "/x/Patient?name=Sarah").ShouldBeNull();
        resolver.QueryOf(patient, canonical + "Patient?name=Sarah").ShouldBeNull();
    }

    private static void AssertPathAbsoluteIsTheBasePath(LinkResolver resolver, string canonicalBase)
    {
        ResourceType patient = ResourceType.Parse("Patient");
        int slash = canonicalBase.IndexOf('/', "https://".Length, StringComparison.Ordinal);
        string basePath = slash < 0 ? string.Empty : canonicalBase[slash..];
        resolver.QueryOf(patient, basePath + "/Patient?name=Sarah").ShouldBe("name=Sarah");
        resolver.QueryOf(patient, basePath + "/x/Patient?name=Sarah").ShouldBeNull();
    }

    private static ShardDescriptor Shard(string baseUrl, string linkBaseAlias)
    {
        var options = new ShardOptions
        {
            Id = "east",
            Alias = "k7q2",
            BaseUrl = baseUrl,
            Profile = ShardHarness.Follow.Name,
            Auth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.synthetic.example" },
        };
        options.LinkBaseAliases.Add(linkBaseAlias);
        return ShardRegistry.Create([options], [ShardHarness.Follow]).Shards.Single();
    }

    // ShardDescriptor's constructor is internal to Core and the registry (which owns canonicalisation) cannot produce a
    // bad canonical entry, so the resolver's invariant failure is reachable only through the constructor.
    private static ShardDescriptor Rebuild(ShardDescriptor source, string canonicalBase, IReadOnlyList<string> canonicalAliases)
    {
        ConstructorInfo constructor = typeof(ShardDescriptor).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        return (ShardDescriptor)constructor.Invoke([source.Id, source.Alias, canonicalBase, canonicalAliases, source.Profile, source.Auth, source.WriteAuth, source.Ordinal]);
    }
}
