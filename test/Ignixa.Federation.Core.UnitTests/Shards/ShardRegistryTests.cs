using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Shards.TestShards;

namespace Ignixa.Federation.Core.UnitTests.Shards;

public sealed class ShardRegistryTests
{
    [Fact]
    public void Shards_AreInInputOrder_WithZeroBasedOrdinals_AndSeventeenIsNotAnError()
    {
        ShardOptions[] input = [.. Enumerable.Range(0, 17).Select(i => Shard($"shard-{i}", $"s{i}", $"https://shard{i}.example/fhir"))];

        ShardRegistry registry = Create(input);

        registry.Shards.Select(s => s.Id.Value).ShouldBe(input.Select(s => s.Id));
        registry.Shards.Select(s => s.Ordinal).ShouldBe(Enumerable.Range(0, 17));
    }

    [Fact]
    public void Descriptor_CarriesTheValidatedShard()
    {
        ShardOptions east = Shard("east", "k7q2", "https://East.Example:443/fhir/", "https://east-private.example/fhir");

        ShardDescriptor shard = Create(east).Shards.ShouldHaveSingleItem();

        shard.Id.ShouldBe(ShardId.Parse("east"));
        shard.Alias.ShouldBe(ShardAlias.Parse("k7q2"));
        shard.BaseUrl.ShouldBe(new Uri("https://east.example/fhir"));
        shard.LinkBaseAliases.ShouldBe([new Uri("https://east-private.example/fhir")]);
        shard.Profile.ShouldBeSameAs(MicrosoftFhirServer);
        ManagedIdentityAuth auth = shard.Auth.ShouldBeOfType<ManagedIdentityAuth>();
        auth.Resource.ShouldBe("https://fhir.example");
        auth.ClientId.ShouldBeNull();
        shard.Ordinal.ShouldBe(0);
    }

    /// <summary>
    /// Core is a package: the factories shipped before vNext keep their exact signatures, parameter names included, so a
    /// precompiled consumer binds and a named-argument caller compiles. They build with writes disabled.
    /// </summary>
    [Fact]
    public void TheShippedFactorySignatures_AreUnchanged()
    {
        Type[] tryCreate =
        [
            typeof(IEnumerable<ShardOptions>), typeof(IEnumerable<BackendProfile>),
            typeof(ShardRegistry).MakeByRefType(), typeof(IReadOnlyList<string>).MakeByRefType(),
        ];
        System.Reflection.MethodInfo? shippedTryCreate = typeof(ShardRegistry).GetMethod(nameof(ShardRegistry.TryCreate), tryCreate);
        System.Reflection.MethodInfo? shippedCreate = typeof(ShardRegistry).GetMethod(
            nameof(ShardRegistry.Create), [typeof(IEnumerable<ShardOptions>), typeof(IEnumerable<BackendProfile>)]);

        shippedTryCreate.ShouldNotBeNull().ReturnType.ShouldBe(typeof(bool));
        shippedTryCreate.GetParameters().Select(p => p.Name).ShouldBe(["shards", "profiles", "registry", "errors"]);
        shippedCreate.ShouldNotBeNull().ReturnType.ShouldBe(typeof(ShardRegistry));
        shippedCreate.GetParameters().Select(p => p.Name).ShouldBe(["shards", "profiles"]);
        typeof(ShardRegistry).GetMethods().Where(m => m.Name is nameof(ShardRegistry.TryCreate) or nameof(ShardRegistry.Create))
            .SelectMany(m => m.GetParameters()).ShouldNotContain(p => p.IsOptional, "an optional parameter would make the overloads ambiguous");
    }

    /// <summary>
    /// The startup check of one write-credential pair needs no profile and builds no registry, and names the shard by the
    /// configured index it is given, sparse or zero-padded, never a list position.
    /// </summary>
    [Fact]
    public void ValidateWriteAuth_ChecksOnePairFromConfigurationAlone_AtItsConfiguredIndex()
    {
        ShardOptions noWrites = East();
        noWrites.Profile = "not-a-supplied-profile";
        ShardOptions separate = West();
        separate.WriteAuth = Auth("ManagedIdentity", "writer-mi", null, "https://fhir.example", "unused");
        ShardOptions same = East();
        same.WriteAuth = Auth("ManagedIdentity", null, null, "https://fhir-write.example", "unused");
        ShardOptions incomplete = East();
        incomplete.WriteAuth = new AuthOptions { Type = "ClientCredentials", Resource = "https://fhir.example" };

        ShardRegistry.ValidateWriteAuth(noWrites, "0").ShouldBeEmpty("a profile problem is not a write-credential problem");
        ShardRegistry.ValidateWriteAuth(separate, "1").ShouldBeEmpty();
        ShardRegistry.ValidateWriteAuth(same, "5").ShouldBe(["Federation:Shards:5:WriteAuth: must name a different principal from Auth."]);
        ShardRegistry.ValidateWriteAuth(same, "01").ShouldBe(["Federation:Shards:01:WriteAuth: must name a different principal from Auth."]);
        ShardRegistry.ValidateWriteAuth(incomplete, "7").ShouldBe([
            "Federation:Shards:7:WriteAuth:TenantId: is required.",
            "Federation:Shards:7:WriteAuth:ClientId: is required.",
            "Federation:Shards:7:WriteAuth:SecretName: is required.",
        ]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("east")]
    [InlineData("-1")]
    [InlineData(" 1")]
    [InlineData("1\nFederation:Shards:0:WriteAuth: forged")]
    [InlineData("\u0661")]
    [InlineData("1\u0000")]
    [InlineData("\u00001")]
    public void ValidateWriteAuth_RefusesAnIndexThatIsNotDecimal_WithoutEchoingIt(string index)
    {
        ArgumentException failure = Should.Throw<ArgumentException>(() => ShardRegistry.ValidateWriteAuth(East(), index));

        failure.ParamName.ShouldBe("configurationIndex");
        if (!string.IsNullOrEmpty(index))
        {
            failure.Message.ShouldNotContain(index);
        }
    }

    [Fact]
    public void ValidateWriteAuth_AgainstAGivenReadCredential_ComparesWithThatCredentialNotTheShardsAuth()
    {
        ShardOptions shard = West();
        shard.WriteAuth = Auth("ManagedIdentity", "writer-mi", null, "https://fhir.example", "unused");
        ShardOptions readAsWriter = West();
        readAsWriter.Auth = Auth("ManagedIdentity", "WRITER-MI", null, "https://fhir-read.example", "unused");
        ShardOptions readAsOther = West();
        readAsOther.Auth = Auth("ManagedIdentity", "reader-mi", null, "https://fhir.example", "unused");
        ShardAuth writerRead = ShardRegistry.Create([readAsWriter], Profiles).Shards.ShouldHaveSingleItem().Auth;
        ShardAuth otherRead = ShardRegistry.Create([readAsOther], Profiles).Shards.ShouldHaveSingleItem().Auth;

        ShardRegistry.ValidateWriteAuth(shard, "3").ShouldBeEmpty("the shard's own Auth is a different principal");
        ShardRegistry.ValidateWriteAuth(shard, "3", writerRead).ShouldBe(["Federation:Shards:3:WriteAuth: must name a different principal from Auth."]);
        ShardRegistry.ValidateWriteAuth(shard, "3", otherRead).ShouldBeEmpty();
        ShardRegistry.ValidateWriteAuth(West(), "3", writerRead).ShouldBeEmpty("no write credential");
        Should.Throw<ArgumentNullException>(() => ShardRegistry.ValidateWriteAuth(shard, "3", null!)).ParamName.ShouldBe("readAuth");
        Should.Throw<ArgumentException>(() => ShardRegistry.ValidateWriteAuth(shard, "3\u0000", otherRead)).ParamName.ShouldBe("configurationIndex");
    }

    [Fact]
    public void HasSameShardsAndReadPrincipalsAs_RequiresTheSameVersionAndTheSameReadPrincipalAtEachOrdinal()
    {
        ShardRegistry registry = ShardRegistry.Create([East(), West()], Profiles);
        ShardOptions eastAsOther = East();
        eastAsOther.Auth = Auth("ManagedIdentity", "other-reader", null, "https://fhir.example", "unused");
        ShardOptions eastOtherResource = East();
        eastOtherResource.Auth = Auth("ManagedIdentity", null, null, "https://fhir-elsewhere.example", "unused");
        ShardOptions eastWithWrites = East();
        eastWithWrites.WriteAuth = Auth("ManagedIdentity", "writer-mi", null, "https://fhir.example", "unused");

        registry.HasSameShardsAndReadPrincipalsAs(ShardRegistry.Create([East(), West()], Profiles)).ShouldBeTrue();
        registry.HasSameShardsAndReadPrincipalsAs(ShardRegistry.Create([eastOtherResource, West()], Profiles)).ShouldBeTrue("the same principal, whatever its audience");
        registry.HasSameShardsAndReadPrincipalsAs(ShardRegistry.Create([eastWithWrites, West()], Profiles, writesEnabled: true)).ShouldBeTrue("write credentials are not compared");
        registry.HasSameShardsAndReadPrincipalsAs(ShardRegistry.Create([eastAsOther, West()], Profiles)).ShouldBeFalse("another read principal");
        registry.HasSameShardsAndReadPrincipalsAs(ShardRegistry.Create([West(), East()], Profiles)).ShouldBeFalse("another order");
        registry.HasSameShardsAndReadPrincipalsAs(ShardRegistry.Create([East()], Profiles)).ShouldBeFalse("another set");
        Should.Throw<ArgumentNullException>(() => registry.HasSameShardsAndReadPrincipalsAs(null!)).ParamName.ShouldBe("other");
    }

    /// <summary>
    /// Read equivalence is stricter than write separation: a multitenant app has a separate service principal in each
    /// tenant, so client credentials read as the same principal only with the same client id and the same tenant. A tenant
    /// spelled as a domain in one and a GUID in the other cannot be matched offline and is not equivalent. A managed
    /// identity and an app registration are never equivalent.
    /// </summary>
    [Fact]
    public void HasSameShardsAndReadPrincipalsAs_RequiresTheSameTenantForClientCredentials()
    {
        ShardRegistry Registry(string clientId, string tenantId, string resource = "https://fhir.example", string secret = "east-secret")
        {
            ShardOptions east = East();
            east.Auth = Auth("ClientCredentials", clientId, tenantId, resource, secret);
            return ShardRegistry.Create([east, West()], Profiles);
        }

        const string Tenant = "11111111-1111-1111-1111-111111111111";
        ShardRegistry registry = Registry("reader-app", Tenant);

        registry.HasSameShardsAndReadPrincipalsAs(Registry("READER-APP", Tenant.ToUpperInvariant(), "https://other.example", "other-secret"))
            .ShouldBeTrue("the same app in the same tenant, whatever the case, audience or secret reference");
        registry.HasSameShardsAndReadPrincipalsAs(Registry("reader-app", "22222222-2222-2222-2222-222222222222")).ShouldBeFalse("the same app in another tenant");
        registry.HasSameShardsAndReadPrincipalsAs(Registry("reader-app", "contoso.onmicrosoft.com")).ShouldBeFalse("a tenant domain cannot be matched to a GUID");

        ShardOptions managed = East();
        managed.Auth = Auth("ManagedIdentity", "reader-app", null, "https://fhir.example", "unused");
        registry.HasSameShardsAndReadPrincipalsAs(ShardRegistry.Create([managed, West()], Profiles)).ShouldBeFalse("a managed identity is not the app registration");
    }

    /// <summary>The write separation rule is unchanged: one client id is one principal in any tenant.</summary>
    [Fact]
    public void ValidateWriteAuth_StillTreatsOneClientIdAsOnePrincipal_InAnyTenant()
    {
        ShardOptions shard = East();
        shard.Auth = Auth("ClientCredentials", "shared-app", "11111111-1111-1111-1111-111111111111", "https://fhir.example", "read-secret");
        shard.WriteAuth = Auth("ClientCredentials", "shared-app", "22222222-2222-2222-2222-222222222222", "https://fhir.example", "write-secret");

        ShardRegistry.ValidateWriteAuth(shard, "0").ShouldNotBeEmpty();
    }

    [Fact]
    public void ValidateWriteAuth_RefusesNullArguments()
    {
        Should.Throw<ArgumentNullException>(() => ShardRegistry.ValidateWriteAuth(null!, "0")).ParamName.ShouldBe("shard");
        Should.Throw<ArgumentNullException>(() => ShardRegistry.ValidateWriteAuth(East(), null!)).ParamName.ShouldBe("configurationIndex");
    }

    [Fact]
    public void WriteAuth_IsAbsentUnlessConfigured()
    {
        Create(East()).Shards.ShouldHaveSingleItem().WriteAuth.ShouldBeNull();
    }

    [Fact]
    public void WriteAuth_IsParsedLikeAuth_AndDoesNotChangeTheRegistryVersion()
    {
        ShardOptions east = East();
        string version = Create(east).Version;
        east.WriteAuth = new AuthOptions { Type = "ManagedIdentity", Resource = "https://fhir.example", ClientId = "writer" };

        ShardRegistry registry = ShardRegistry.Create([east], Profiles, writesEnabled: true);

        ManagedIdentityAuth write = registry.Shards.ShouldHaveSingleItem().WriteAuth.ShouldBeOfType<ManagedIdentityAuth>();
        write.Resource.ShouldBe("https://fhir.example");
        write.ClientId.ShouldBe("writer");
        registry.Version.ShouldBe(version, "rotating or adding a write credential must not invalidate continuations");
    }

    [Fact]
    public void WriteAuth_ThatIsTheReadIdentity_IsAnError()
    {
        ShardOptions east = East();
        east.WriteAuth = new AuthOptions { Type = east.Auth!.Type, Resource = east.Auth.Resource, ClientId = east.Auth.ClientId };

        ShardRegistry.TryCreate([east], Profiles, writesEnabled: true, out _, out IReadOnlyList<string> errors).ShouldBeFalse();
        errors.ShouldBe(["Federation:Shards:0:WriteAuth: must name a different principal from Auth."]);
    }

    /// <summary>
    /// The principal, not the credential record, must differ: a different token audience or secret reference is still the
    /// same identity. Client ids compare case-insensitively and across types, and the tenant is not consulted, so a tenant
    /// spelled as a domain and as a GUID cannot disguise the same app.
    /// </summary>
    [Theory]
    [InlineData("ManagedIdentity", null, null, "ManagedIdentity", null, null, "the host's system-assigned identity, another audience")]
    [InlineData("ManagedIdentity", "reader-mi", null, "ManagedIdentity", "reader-mi", null, "the same user-assigned identity, another audience")]
    [InlineData("ManagedIdentity", "reader-mi", null, "ManagedIdentity", "READER-MI", null, "client ids are not case-sensitive")]
    [InlineData("ClientCredentials", "reader-app", "tenant-a", "ClientCredentials", "reader-app", "tenant-a", "the same app, another secret and audience")]
    [InlineData("ClientCredentials", "reader-app", "tenant-a", "ClientCredentials", "reader-app", "contoso.example", "the same app, its tenant spelled differently")]
    [InlineData("ManagedIdentity", "shared-id", null, "ClientCredentials", "shared-id", "tenant-a", "one client id is one principal, whatever the type")]
    public void WriteAuth_NamingTheReadPrincipal_IsAnError(
        string readType, string? readClient, string? readTenant, string writeType, string? writeClient, string? writeTenant, string because)
    {
        ShardOptions east = East();
        east.Auth = Auth(readType, readClient, readTenant, "https://fhir.example", "read-secret");
        east.WriteAuth = Auth(writeType, writeClient, writeTenant, "https://fhir-write.example", "write-secret");

        ShardRegistry.TryCreate([east], Profiles, writesEnabled: true, out _, out IReadOnlyList<string> errors).ShouldBeFalse(because);
        errors.ShouldBe(["Federation:Shards:0:WriteAuth: must name a different principal from Auth."]);
    }

    [Theory]
    [InlineData("ManagedIdentity", null, null, "ManagedIdentity", "writer-mi", null)]
    [InlineData("ManagedIdentity", "reader-mi", null, "ManagedIdentity", null, null)]
    [InlineData("ClientCredentials", "reader-app", "tenant-a", "ClientCredentials", "writer-app", "tenant-a")]
    [InlineData("ManagedIdentity", null, null, "ClientCredentials", "writer-app", "tenant-a")]
    public void WriteAuth_NamingAnotherPrincipal_IsAccepted(
        string readType, string? readClient, string? readTenant, string writeType, string? writeClient, string? writeTenant)
    {
        ShardOptions east = East();
        east.Auth = Auth(readType, readClient, readTenant, "https://fhir.example", "read-secret");
        east.WriteAuth = Auth(writeType, writeClient, writeTenant, "https://fhir.example", "write-secret");

        ShardRegistry.TryCreate([east], Profiles, writesEnabled: true, out ShardRegistry? registry, out _).ShouldBeTrue();
        registry.Shards.ShouldHaveSingleItem().WriteAuth.ShouldNotBeNull();
    }

    /// <summary>With writes disabled, write-only settings are inert: neither parsed nor validated, and invisible to the version.</summary>
    [Theory]
    [InlineData("Bogus", null)]
    [InlineData("ClientCredentials", null)]
    [InlineData("ManagedIdentity", null)]
    [InlineData("ManagedIdentity", "writer")]
    public void WriteAuth_IsIgnoredWhenWritesAreDisabled(string type, string? clientId)
    {
        string version = Create(East()).Version;
        ShardOptions east = East();
        east.WriteAuth = new AuthOptions { Type = type, Resource = "https://fhir-write.example", ClientId = clientId };

        ShardRegistry.TryCreate([east], Profiles, out ShardRegistry? registry, out IReadOnlyList<string> errors).ShouldBeTrue();

        errors.ShouldBeEmpty();
        registry.Shards.ShouldHaveSingleItem().WriteAuth.ShouldBeNull();
        registry.Version.ShouldBe(version);
        ShardRegistry.Create([east], Profiles).Shards.ShouldHaveSingleItem().WriteAuth.ShouldBeNull();
    }

    [Fact]
    public void InvalidWriteAuth_IsReportedAtItsOwnPath()
    {
        ShardOptions east = East();
        east.WriteAuth = new AuthOptions { Type = "ClientCredentials", Resource = "https://fhir.example" };

        ShardRegistry.TryCreate([east], Profiles, writesEnabled: true, out _, out IReadOnlyList<string> errors).ShouldBeFalse();
        errors.ShouldBe([
            "Federation:Shards:0:WriteAuth:TenantId: is required.",
            "Federation:Shards:0:WriteAuth:ClientId: is required.",
            "Federation:Shards:0:WriteAuth:SecretName: is required.",
        ]);
    }

    [Fact]
    public void MutatingTheInputAfterCreation_ChangesNothing()
    {
        ShardOptions east = East("https://east-private.example/fhir");
        var input = new List<ShardOptions> { east, West() };
        ShardRegistry registry = ShardRegistry.Create(input, Profiles);
        string version = registry.Version;

        east.Id = "changed";
        east.Alias = "changed";
        east.BaseUrl = "https://changed.example";
        east.LinkBaseAliases.Clear();
        east.Auth!.Resource = "https://changed.example";
        input.Reverse();
        input.Add(Shard("north", "n1", "https://north.example"));

        registry.Shards.Select(s => s.Id.Value).ShouldBe(["east", "west"]);
        registry.Shards[0].BaseUrl.ShouldBe(new Uri("https://east.example/fhir"));
        registry.Shards[0].LinkBaseAliases.ShouldBe([new Uri("https://east-private.example/fhir")]);
        registry.Shards[0].Auth.ShouldBeOfType<ManagedIdentityAuth>().Resource.ShouldBe("https://fhir.example");
        registry.Version.ShouldBe(version);
    }

    [Fact]
    public void Lookups_FindShardsByIdAndAlias_AndMissNothingElse()
    {
        ShardRegistry registry = Create(East(), West());

        registry.TryGetById(ShardId.Parse("west"), out ShardDescriptor? byId).ShouldBeTrue();
        byId!.Ordinal.ShouldBe(1);
        registry.TryGetByAlias(ShardAlias.Parse("k7q2"), out ShardDescriptor? byAlias).ShouldBeTrue();
        byAlias!.Id.Value.ShouldBe("east");

        registry.TryGetById(ShardId.Parse("West"), out ShardDescriptor? missingId).ShouldBeFalse();
        missingId.ShouldBeNull();
        registry.TryGetByAlias(ShardAlias.Parse("p9xn"), out ShardDescriptor? missingAlias).ShouldBeFalse();
        missingAlias.ShouldBeNull();
    }

    [Fact]
    public void Empty_IsAnError()
    {
        Errors().ShouldBe(["Federation:Shards: at least one shard is required."]);
    }

    [Fact]
    public void NullEntry_IsAnError()
    {
        SingleError("Federation:Shards:1", East(), null!);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" east")]
    [InlineData(null)]
    public void InvalidId_IsAnError(string? id)
    {
        ShardOptions shard = East();
        shard.Id = id;

        SingleError("Federation:Shards:0:Id", shard);
    }

    [Theory]
    [InlineData("K7Q2")]
    [InlineData("-k7")]
    [InlineData("")]
    [InlineData(null)]
    public void InvalidAlias_IsAnError_AndIsNeverLowercased(string? alias)
    {
        ShardOptions shard = East();
        shard.Alias = alias;

        SingleError("Federation:Shards:0:Alias", shard);
    }

    [Fact]
    public void DuplicateId_IsAnError()
    {
        SingleError("Federation:Shards:1:Id", East(), Shard("east", "p9xm", "https://west.example/fhir"));
    }

    [Fact]
    public void IdsDifferingOnlyInCase_AreDistinct()
    {
        Create(East(), Shard("East", "p9xm", "https://west.example/fhir")).Shards.Count.ShouldBe(2);
    }

    [Fact]
    public void DuplicateAlias_IsAnError()
    {
        SingleError("Federation:Shards:1:Alias", East(), Shard("west", "k7q2", "https://west.example/fhir"));
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("microsoftfhirserver")]
    [InlineData("")]
    [InlineData(null)]
    public void ProfileNotSupplied_IsAnError(string? profile)
    {
        ShardOptions shard = East();
        shard.Profile = profile;

        SingleError("Federation:Shards:0:Profile", shard);
    }

    [Fact]
    public void Profile_IsMatchedByName()
    {
        ShardOptions west = West();
        west.Profile = "Ignixa";

        Create(East(), west).Shards[1].Profile.ShouldBeSameAs(IgnixaProfile);
    }

    [Fact]
    public void AllErrors_AreCollected()
    {
        ShardOptions badAlias = East();
        badAlias.Alias = "BAD";
        ShardOptions badBaseAndProfile = West();
        badBaseAndProfile.BaseUrl = "http://west.example/fhir";
        badBaseAndProfile.Profile = "Unknown";

        IReadOnlyList<string> errors = Errors(badAlias, badBaseAndProfile, Shard("east", "n1", "https://north.example"));

        errors.Count.ShouldBe(4);
        errors.ShouldContain(e => e.StartsWith("Federation:Shards:0:Alias: ", StringComparison.Ordinal));
        errors.ShouldContain(e => e.StartsWith("Federation:Shards:1:BaseUrl: ", StringComparison.Ordinal));
        errors.ShouldContain(e => e.StartsWith("Federation:Shards:1:Profile: ", StringComparison.Ordinal));
        errors.ShouldContain(e => e.StartsWith("Federation:Shards:2:Id: ", StringComparison.Ordinal));
    }

    [Fact]
    public void Create_ThrowsWithEveryError()
    {
        ShardOptions badAlias = East();
        badAlias.Alias = "BAD";
        ShardOptions badProfile = West();
        badProfile.Profile = "Unknown";

        ArgumentException ex = Should.Throw<ArgumentException>(() => Create(badAlias, badProfile));

        ex.Message.ShouldContain("Federation:Shards:0:Alias: ");
        ex.Message.ShouldContain("Federation:Shards:1:Profile: ");
    }

    [Fact]
    public void Success_ReportsNoErrors()
    {
        ShardRegistry.TryCreate([East()], Profiles, out ShardRegistry? registry, out IReadOnlyList<string> errors).ShouldBeTrue();

        registry.ShouldNotBeNull();
        errors.ShouldBeEmpty();
    }

    [Fact]
    public void InvalidArguments_AreProgrammingErrors()
    {
        Should.Throw<ArgumentNullException>(() => ShardRegistry.TryCreate(null!, Profiles, out _, out _)).ParamName.ShouldBe("shards");
        Should.Throw<ArgumentNullException>(() => ShardRegistry.TryCreate([East()], null!, out _, out _)).ParamName.ShouldBe("profiles");
        Should.Throw<ArgumentException>(() => ShardRegistry.TryCreate([East()], [MicrosoftFhirServer, null!], out _, out _));
        Should.Throw<ArgumentException>(() => ShardRegistry.TryCreate([East()], [MicrosoftFhirServer, MicrosoftFhirServer], out _, out _));
    }

    [Theory]
    [InlineData("https://fhir-east.internal/", "https://fhir-east.internal/Patient/A1")]
    [InlineData("https://east.example/fhir/", "https://east.example/fhir/Patient/A1")]
    [InlineData("https://east.example/fhir/R4", "https://east.example/fhir/R4/Patient/A1")]
    public void FullUrl_IsCanonicalBaseThenTypeThenId(string configuredBase, string expected)
    {
        ShardRegistry registry = Create(Shard("east", "k7q2", configuredBase));

        registry.FullUrl(Key("east", "Patient", "A1")).ShouldBe(expected);
    }

    [Theory]
    [InlineData("a.b")]
    [InlineData(".")]
    [InlineData("..")]
    public void FullUrl_KeepsDotIdsVerbatim(string id)
    {
        ShardRegistry registry = Create(East());

        registry.FullUrl(Key("east", "Patient", id)).ShouldBe($"https://east.example/fhir/Patient/{id}");
    }

    [Fact]
    public void SameTypeAndIdOnTwoShards_AreTwoResourcesWithTwoUrls()
    {
        ShardRegistry registry = Create(East(), West());
        ResourceKey east = Key("east", "Patient", "A1");
        ResourceKey west = Key("west", "Patient", "A1");

        east.ShouldNotBe(west);
        registry.FullUrl(east).ShouldBe("https://east.example/fhir/Patient/A1");
        registry.FullUrl(west).ShouldBe("https://west.example/fhir/Patient/A1");
    }

    [Fact]
    public void FullUrl_OfAnUnknownShard_IsRejected()
    {
        ShardRegistry registry = Create(East());

        Should.Throw<ArgumentException>(() => registry.FullUrl(Key("west", "Patient", "A1")));
        Should.Throw<ArgumentNullException>(() => registry.FullUrl(null!));
    }

    private static ResourceKey Key(string shard, string type, string id) =>
        new(ShardId.Parse(shard), ResourceType.Parse(type), ResourceId.Parse(id));

    private static AuthOptions Auth(string type, string? clientId, string? tenantId, string resource, string secret) =>
        type == "ClientCredentials"
            ? new AuthOptions { Type = type, ClientId = clientId, TenantId = tenantId, Resource = resource, SecretName = secret }
            : new AuthOptions { Type = type, ClientId = clientId, Resource = resource };
}
