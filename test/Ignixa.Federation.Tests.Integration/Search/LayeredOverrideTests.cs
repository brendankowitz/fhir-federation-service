using System.Text;
using System.Text.Json.Nodes;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Tests.Integration.Writes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// With layered configuration, a higher-priority source that sets a grant or credential section itself (<c>null</c>,
/// <c>""</c> or <c>[]</c>) overrides it; the merged view would still show a lower-priority source's children under it, and
/// reading that would keep the grants or credential the override meant to replace. For <c>Roles</c>, <c>WriteRoles</c>,
/// <c>Auth</c> and <c>WriteAuth</c> the override wins, so the section is the override's value, which fails startup with the
/// section's path-only message. An override that supplies children of its own still merges as before.
/// </summary>
public sealed class LayeredOverrideTests
{
    private const string RolesInvalid = "Federation:Host:Roles is missing or invalid.";
    private const string WriteRolesInvalid = "Federation:Host:WriteRoles is missing or invalid.";

    public static TheoryData<string> Overrides => ["null", "\"\"", "[]"];

    [Theory]
    [MemberData(nameof(Overrides))]
    public async Task ARolesOverride_FailsStartup(string value)
    {
        Exception failure = await StartFailureAsync(Override("Host", new JsonObject { ["Roles"] = JsonNode.Parse(value) }), writes: false);

        failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("Federation:Host:Roles is missing or invalid.");
    }

    [Theory]
    [MemberData(nameof(Overrides))]
    public async Task AWriteRolesOverride_WithWritesOn_FailsStartup(string value)
    {
        Exception failure = await StartFailureAsync(Override("Host", new JsonObject { ["WriteRoles"] = JsonNode.Parse(value) }), writes: true);

        failure.Message.ShouldBe("Federation:Host:WriteRoles is missing or invalid.");
    }

    [Theory]
    [MemberData(nameof(Overrides))]
    public async Task AnAuthOverride_FailsStartup(string value)
    {
        Exception failure = await StartFailureAsync(Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = JsonNode.Parse(value) } }), writes: false);

        failure.Message.ShouldBe("Federation:Shards:0:Auth: must be an object holding the credential's settings.");
    }

    [Theory]
    [MemberData(nameof(Overrides))]
    public async Task AWriteAuthOverride_WithWritesOn_FailsStartup(string value)
    {
        Exception failure = await StartFailureAsync(Override("Shards", new JsonObject { ["0"] = new JsonObject { ["WriteAuth"] = JsonNode.Parse(value) } }), writes: true);

        failure.Message.ShouldBe("Federation:Shards:0:WriteAuth: must be an object holding the write credential's settings.");
    }

    /// <summary>In catalog mode the override is refused before the transport sends anything or acquires a credential.</summary>
    [Fact]
    public async Task AnAuthOverride_FailsACatalogStart_BeforeAnyOwnerCall()
    {
        await using var rig = new CatalogBackendRig();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""{"Federation":{"Shards":{"0":{"Auth":null}}}}"""));

        Exception? failure = await rig.TryStartAsync(overlay: new JsonStreamConfigurationSource { Stream = stream });

        failure.ShouldNotBeNull().Message.ShouldBe("Federation:Shards:0:Auth: must be an object holding the credential's settings.");
        rig.Owners.East.Requests.ShouldBeEmpty();
        rig.Owners.West.Requests.ShouldBeEmpty();
        rig.Credentials.Calls.ShouldBe(0);
    }

    /// <summary>An override with children of its own merges with the base, as before, and starts.</summary>
    [Fact]
    public async Task OverridesWithChildren_StillMerge_AndStart()
    {
        JsonObject root = Override("Host", new JsonObject
        {
            ["Roles"] = new JsonObject { ["Other.Reader"] = new JsonArray("Patient") },
            ["WriteRoles"] = new JsonObject { ["Other.Writer"] = new JsonArray("Patient") },
        });
        ((JsonObject)root["Federation"]!)["Shards"] = new JsonObject
        {
            ["0"] = new JsonObject
            {
                ["Auth"] = new JsonObject { ["Resource"] = "https://fhir.example" },
                ["WriteAuth"] = new JsonObject { ["ClientId"] = "federation-writer" },
            },
        };

        await using WebApplication host = Build(root, writes: true);
        host.UseRouting();
        host.UsePrimarySearchBudget();
        await host.StartAsync(TestContext.Current.CancellationToken);

        host.Services.GetRequiredService<SearchHostSettings>().RoleGrants.Keys.ShouldContain("Federation.Reader");
        host.Services.GetRequiredService<SearchHostSettings>().RoleGrants.Keys.ShouldContain("Other.Reader");
        host.Services.GetRequiredService<FederationPolicy>().Writes.RoleGrants.Keys.ShouldBe([QualifiedWriteTests.WriterRole, "Other.Writer"], ignoreOrder: true);
    }

    /// <summary>
    /// The cutoff applies at every node under a grant or credential section, not only the section: a higher-priority
    /// <c>null</c>, <c>""</c> or <c>[]</c> at a role, a type entry or a credential field never leaves the lower source's
    /// children of that node in force. Each fails startup with the section's path-only message.
    /// </summary>
    [Theory]
    [InlineData("Roles", "section")]
    [InlineData("Roles", "role")]
    [InlineData("Roles", "entry")]
    [InlineData("WriteRoles", "section")]
    [InlineData("WriteRoles", "role")]
    [InlineData("WriteRoles", "entry")]
    [InlineData("Auth", "section")]
    [InlineData("Auth", "field")]
    [InlineData("WriteAuth", "section")]
    [InlineData("WriteAuth", "field")]
    public async Task AnOverrideAtAnyDepth_FailsStartup(string section, string depth)
    {
        ArgumentNullException.ThrowIfNull(section);
        foreach (string clear in new[] { "null", "\"\"", "[]" })
        {
            JsonNode? value = JsonNode.Parse(clear);
            (JsonObject overrideRoot, string expected) = (section, depth) switch
            {
                ("Roles", "section") => (Override("Host", new JsonObject { ["Roles"] = value }), RolesInvalid),
                ("Roles", "role") => (Override("Host", new JsonObject { ["Roles"] = new JsonObject { ["Federation.Reader"] = value } }), RolesInvalid),
                ("Roles", _) => (Override("Host", new JsonObject { ["Roles"] = new JsonObject { ["Federation.Reader"] = new JsonObject { ["0"] = value } } }), RolesInvalid),
                ("WriteRoles", "section") => (Override("Host", new JsonObject { ["WriteRoles"] = value }), WriteRolesInvalid),
                ("WriteRoles", "role") => (Override("Host", new JsonObject { ["WriteRoles"] = new JsonObject { [QualifiedWriteTests.WriterRole] = value } }), WriteRolesInvalid),
                ("WriteRoles", _) => (Override("Host", new JsonObject { ["WriteRoles"] = new JsonObject { [QualifiedWriteTests.WriterRole] = new JsonObject { ["0"] = value } } }), WriteRolesInvalid),
                ("Auth", "section") => (Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = value } }), "Federation:Shards:0:Auth: must be an object holding the credential's settings."),
                ("Auth", _) => (Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = new JsonObject { ["Resource"] = value } } }), "Federation:Shards:0:Auth:Resource: must be a single non-blank value; omit it to leave it unset."),
                ("WriteAuth", "section") => (Override("Shards", new JsonObject { ["0"] = new JsonObject { ["WriteAuth"] = value } }), "Federation:Shards:0:WriteAuth: must be an object holding the write credential's settings."),
                _ => (Override("Shards", new JsonObject { ["0"] = new JsonObject { ["WriteAuth"] = new JsonObject { ["ClientId"] = value } } }), "Federation:Shards:0:WriteAuth:ClientId: must be a single non-blank value; omit it to leave it unset."),
            };

            Exception failure = await StartFailureAsync(overrideRoot, writes: section.StartsWith("Write", StringComparison.Ordinal));

            failure.Message.ShouldBe(expected, $"{section} cleared at the {depth} with {clear}");
        }
    }

    /// <summary>A clear of a role in a middle source is not revived by a source above it that supplies the role again.</summary>
    [Theory]
    [InlineData("Roles", "Federation.Reader")]
    [InlineData("WriteRoles", QualifiedWriteTests.WriterRole)]
    public async Task ARoleClearedInAMiddleSource_IsNotRevivedByASourceAboveIt(string grants, string role)
    {
        JsonObject middle = Override("Host", new JsonObject { [grants] = new JsonObject { [role] = null } });
        KeyValuePair<string, string?>[] top = [Pair($"Federation:Host:{grants}:{role}", ""), Pair($"Federation:Host:{grants}:{role}:1", "Observation")];

        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            await using WebApplication host = Build(middle, writes: grants == "WriteRoles", top);
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.Message.ShouldBe(grants == "Roles" ? RolesInvalid : WriteRolesInvalid);
    }

    /// <summary>
    /// The highest source that clears a section is a cutoff. A source above it may report the section with an empty value
    /// and children of its own, which would merge, but the merged view would also revive the children of the source below
    /// the clear, so the section is refused with its message.
    /// </summary>
    [Theory]
    [InlineData("Roles", "null")]
    [InlineData("Roles", "\"\"")]
    [InlineData("Roles", "[]")]
    [InlineData("WriteRoles", "null")]
    [InlineData("WriteRoles", "\"\"")]
    [InlineData("WriteRoles", "[]")]
    [InlineData("Auth", "null")]
    [InlineData("Auth", "\"\"")]
    [InlineData("Auth", "[]")]
    [InlineData("WriteAuth", "null")]
    [InlineData("WriteAuth", "\"\"")]
    [InlineData("WriteAuth", "[]")]
    public async Task AClearInAMiddleSource_IsNotRevivedByASourceAboveIt(string section, string clear)
    {
        (string Path, JsonObject Middle, KeyValuePair<string, string?>[] Top, string Expected) layers = section switch
        {
            "Roles" => ("Federation:Host:Roles", Override("Host", new JsonObject { ["Roles"] = JsonNode.Parse(clear) }),
                [Pair("Federation:Host:Roles", ""), Pair("Federation:Host:Roles:Other.Reader:0", "Patient")],
                "Federation:Host:Roles is missing or invalid."),
            "WriteRoles" => ("Federation:Host:WriteRoles", Override("Host", new JsonObject { ["WriteRoles"] = JsonNode.Parse(clear) }),
                [Pair("Federation:Host:WriteRoles", ""), Pair("Federation:Host:WriteRoles:Other.Writer:0", "Patient")],
                "Federation:Host:WriteRoles is missing or invalid."),
            "Auth" => ("Federation:Shards:0:Auth", Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = JsonNode.Parse(clear) } }),
                [Pair("Federation:Shards:0:Auth", ""), Pair("Federation:Shards:0:Auth:Resource", "https://fhir.example")],
                "Federation:Shards:0:Auth: must be an object holding the credential's settings."),
            _ => ("Federation:Shards:0:WriteAuth", Override("Shards", new JsonObject { ["0"] = new JsonObject { ["WriteAuth"] = JsonNode.Parse(clear) } }),
                [Pair("Federation:Shards:0:WriteAuth", ""), Pair("Federation:Shards:0:WriteAuth:ClientId", "federation-writer")],
                "Federation:Shards:0:WriteAuth: must be an object holding the write credential's settings."),
        };
        (_, JsonObject middle, KeyValuePair<string, string?>[] top, string expected) = layers;

        Exception failure = await Should.ThrowAsync<Exception>(async () =>
        {
            await using WebApplication host = Build(middle, writes: section.StartsWith("Write", StringComparison.Ordinal), top);
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

        failure.Message.ShouldBe(expected);
    }

    /// <summary>
    /// A source that reports the section with an empty value and children of its own (as the command line does) is that
    /// source's group, not an override: it merges with the sources below it.
    /// </summary>
    [Fact]
    public void ASourceWithAnEmptyParentValueAndItsOwnChildren_StillMerges()
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(Settings(("Federation:Host:Roles:Federation.Reader:0", "Patient")))
            .AddInMemoryCollection([KeyValuePair.Create("Federation:Host:Roles", (string?)""), KeyValuePair.Create("Federation:Host:Roles:Other.Reader:0", (string?)"Observation")])
            .Build();

        SearchHostSettings.Read(configuration).ShouldNotBeNull().RoleGrants.Keys.ShouldBe(["Federation.Reader", "Other.Reader"], ignoreOrder: true);
    }

    /// <summary>The same source without children of its own overrides the grants below it.</summary>
    [Fact]
    public void ASourceWithOnlyAnEmptyParentValue_Overrides()
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(Settings(("Federation:Host:Roles:Federation.Reader:0", "Patient")))
            .AddInMemoryCollection([KeyValuePair.Create("Federation:Host:Roles", (string?)"")])
            .Build();

        Should.Throw<InvalidOperationException>(() => SearchHostSettings.Read(configuration)).Message.ShouldBe("Federation:Host:Roles is missing or invalid.");
    }

    /// <summary>
    /// A configuration added as a source (<c>AddConfiguration</c>) arrives as one provider whose children are already
    /// merged; when it is a root its own sources are expanded, in their own precedence order and recursively, so a clear
    /// inside it is honoured over a lower source inside it or below it, at one or two levels of nesting.
    /// </summary>
    [Theory]
    [InlineData("Roles", 1, "inner")]
    [InlineData("Roles", 1, "outer")]
    [InlineData("Roles", 2, "inner")]
    [InlineData("Roles", 2, "outer")]
    [InlineData("Auth", 1, "inner")]
    [InlineData("Auth", 1, "outer")]
    [InlineData("Auth", 2, "inner")]
    [InlineData("Auth", 2, "outer")]
    public async Task AClearInsideANestedConfiguration_IsHonoured(string section, int levels, string lower)
    {
        (JsonObject clear, string expected) = section == "Roles"
            ? (Override("Host", new JsonObject { ["Roles"] = null }), RolesInvalid)
            : (Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = null } }), "Federation:Shards:0:Auth: must be an object holding the credential's settings.");

        Exception? failure = await TryStartAsync((outer, settings) =>
        {
            // The clear sits in the innermost root, above the lower source: inside that root, or in the outer configuration below the nesting.
            var innermost = new ConfigurationBuilder();
            AddJson(lower == "inner" ? innermost : outer, settings);
            AddJson(innermost, clear);
            IConfiguration nested = innermost.Build();
            for (int level = 1; level < levels; level++)
            {
                nested = new ConfigurationBuilder().AddConfiguration(nested).Build();
            }

            outer.AddConfiguration(nested);
        });

        failure.ShouldNotBeNull($"{section} cleared {levels} level(s) deep over an {lower} source").Message.ShouldBe(expected);
    }

    /// <summary>The control: the same nesting without a clear is expanded and starts, with the nested grants in force.</summary>
    [Fact]
    public async Task ANestedConfigurationWithoutAClear_Starts()
    {
        Exception? failure = await TryStartAsync((outer, settings) =>
        {
            var innermost = new ConfigurationBuilder();
            AddJson(innermost, settings);
            outer.AddConfiguration(new ConfigurationBuilder().AddConfiguration(innermost.Build()).Build());
        });

        failure.ShouldBeNull();
    }

    /// <summary>
    /// An explicit <c>null</c> at a leaf in a nested root wins over a lower value, as in a source added directly, though
    /// the nested root's chained provider reports it as absent: here a nested <c>Auth:ClientId: null</c> over a lower
    /// user-assigned client id fails startup with the field's message instead of keeping the lower identity.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnExplicitNullLeafInANestedRoot_WinsOverALowerValue(int levels)
    {
        Exception? failure = await TryStartAsync((outer, settings) =>
        {
            ((JsonObject)settings["Federation"]!["Shards"]!["0"]!["Auth"]!)["ClientId"] = "lower-reader-0d4e";
            AddJson(outer, settings);
            var innermost = new ConfigurationBuilder();
            AddJson(innermost, Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = new JsonObject { ["ClientId"] = null } } }));
            IConfiguration nested = innermost.Build();
            for (int level = 1; level < levels; level++)
            {
                nested = new ConfigurationBuilder().AddConfiguration(nested).Build();
            }

            outer.AddConfiguration(nested);
        });

        failure.ShouldNotBeNull().Message.ShouldBe("Federation:Shards:0:Auth:ClientId: must be a single non-blank value; omit it to leave it unset.");
        failure.Message.ShouldNotContain("lower-reader-0d4e");
    }

    /// <summary>
    /// A higher source that sets a grant or credential node to an explicit <c>null</c> beside children of its own is a
    /// group, whether it is added directly or inside a nested root: the node has no value, not a lower source's scalar
    /// (which a nested root's chained provider would otherwise let the merged view fall through to), so the group is read
    /// and the host starts.
    /// </summary>
    [Theory]
    [InlineData("Roles", false)]
    [InlineData("Roles", true)]
    [InlineData("Auth", false)]
    [InlineData("Auth", true)]
    public async Task ANullParentWithItsOwnChildren_IsAGroup_NotALowerScalar(string section, bool nested)
    {
        KeyValuePair<string, string?>[] group = section == "Roles"
            ? [Pair("Federation:Host:Roles", null), Pair("Federation:Host:Roles:Federation.Reader:0", "Patient"), Pair("Federation:Host:Roles:Federation.Reader:1", "Observation")]
            : [Pair("Federation:Shards:0:Auth", null), Pair("Federation:Shards:0:Auth:Type", "ManagedIdentity"), Pair("Federation:Shards:0:Auth:Resource", "https://fhir.example")];

        Exception? failure = await TryStartAsync((outer, settings) =>
        {
            // The lower source holds the node as a scalar.
            JsonObject parent = section == "Roles" ? (JsonObject)settings["Federation"]!["Host"]! : (JsonObject)settings["Federation"]!["Shards"]!["0"]!;
            parent[section] = "legacy-scalar";
            AddJson(outer, settings);
            if (nested)
            {
                outer.AddConfiguration(new ConfigurationBuilder().AddInMemoryCollection(group).Build());
            }
            else
            {
                outer.AddInMemoryCollection(group);
            }
        });

        failure.ShouldBeNull($"{section} as a null parent with its own children, {(nested ? "nested" : "direct")}");
    }

    /// <summary>
    /// Three sources at one credential field: the highest supplies the field as a group (children of its own), the middle
    /// sets a valid-looking scalar, and the lowest supplies children. The middle source is a cutoff over the lowest, but
    /// a source above it has children at the field, so the shape is malformed whatever the middle value: the field is
    /// refused with its path-only message, never read as the middle value. Through a flat root and a nested root.
    /// </summary>
    [Theory]
    [InlineData("Auth", "Type", "ManagedIdentity", false)]
    [InlineData("Auth", "Resource", "https://fhir.example", false)]
    [InlineData("Auth", "ClientId", "middle-reader-1f3a", false)]
    [InlineData("Auth", "TenantId", "middle-tenant-1f3a", false)]
    [InlineData("Auth", "SecretName", "middle-secret-1f3a", false)]
    [InlineData("WriteAuth", "Type", "ManagedIdentity", true)]
    [InlineData("WriteAuth", "Resource", "https://fhir.example", true)]
    [InlineData("WriteAuth", "ClientId", "middle-writer-1f3a", true)]
    [InlineData("WriteAuth", "TenantId", "middle-tenant-1f3a", true)]
    [InlineData("WriteAuth", "SecretName", "middle-secret-1f3a", true)]
    public async Task AGroupAboveACutoffAtACredentialField_IsRefused_WhateverTheMiddleValue(string credential, string field, string middle, bool writes)
    {
        ArgumentNullException.ThrowIfNull(field);
        string path = $"Federation:Shards:0:{credential}:{field}";
        foreach (bool nested in new[] { false, true })
        {
            Exception? failure = await TryStartAsync(
                (outer, settings) => AddThreeSources(outer, settings, path, middle, nested),
                writes: writes);

            failure.ShouldNotBeNull($"{path}, {(nested ? "nested" : "flat")}").Message
                .ShouldContain($"{path}: must be a single non-blank value; omit it to leave it unset.");
            failure.Message.ShouldNotContain(middle);
        }
    }

    /// <summary>The same three-source arrangement at a role and at a role entry is refused with the section's message.</summary>
    [Theory]
    [InlineData("Federation:Host:Roles:Federation.Reader", "Patient")]
    [InlineData("Federation:Host:Roles:Federation.Reader:0", "Patient")]
    public async Task AGroupAboveACutoffAtARoleOrEntry_IsRefused(string path, string middle)
    {
        foreach (bool nested in new[] { false, true })
        {
            Exception? failure = await TryStartAsync((outer, settings) => AddThreeSources(outer, settings, path, middle, nested));

            failure.ShouldNotBeNull($"{path}, {(nested ? "nested" : "flat")}").Message.ShouldBe(RolesInvalid);
        }
    }

    /// <summary>
    /// Two sources: a group above a scalar, at a credential field or a role entry, is malformed and refused, whatever the
    /// scalar.
    /// </summary>
    [Theory]
    [InlineData("Federation:Shards:0:Auth:ClientId", "lower-reader-2c9b", "Federation:Shards:0:Auth:ClientId: must be a single non-blank value; omit it to leave it unset.")]
    [InlineData("Federation:Host:Roles:Federation.Reader:0", "Patient", RolesInvalid)]
    public async Task AGroupAboveAScalar_IsRefused(string path, string lower, string expected)
    {
        ArgumentNullException.ThrowIfNull(path);
        Exception? failure = await TryStartAsync((outer, settings) =>
        {
            AddJson(outer, settings);
            outer.AddInMemoryCollection([Pair(path, lower)]);
            outer.AddInMemoryCollection([Pair($"{path}:0", "group-member")]);
        });

        failure.ShouldNotBeNull().Message.ShouldContain(expected);
        failure.Message.ShouldNotContain(lower);
    }

    /// <summary>
    /// The legitimate shape still starts: a higher source supplies children above a clear, with nothing below the clear,
    /// so nothing is revived and the higher source's group is the section.
    /// </summary>
    [Theory]
    [InlineData("Roles")]
    [InlineData("Auth")]
    public async Task ChildrenAboveAClearWithNothingBelowIt_Start(string section)
    {
        Exception? failure = await TryStartAsync((outer, settings) =>
        {
            // The base holds no Roles (or no Auth for shard 0); the clear is the lowest source of the section.
            JsonObject parent = section == "Roles" ? (JsonObject)settings["Federation"]!["Host"]! : (JsonObject)settings["Federation"]!["Shards"]!["0"]!;
            parent.Remove(section);
            AddJson(outer, settings);
            AddJson(outer, section == "Roles"
                ? Override("Host", new JsonObject { ["Roles"] = null })
                : Override("Shards", new JsonObject { ["0"] = new JsonObject { ["Auth"] = null } }));
            outer.AddInMemoryCollection(section == "Roles"
                ? [Pair("Federation:Host:Roles:Other.Reader:0", "Patient")]
                : [Pair("Federation:Shards:0:Auth:Type", "ManagedIdentity"), Pair("Federation:Shards:0:Auth:Resource", "https://fhir.example")]);
        });

        failure.ShouldBeNull();
    }

    // The lowest source (the scripted settings) gains children at the node, the middle sets a scalar, and the highest
    // supplies the node as a group; the middle and highest are added directly, or inside a nested root.
    private static void AddThreeSources(IConfigurationBuilder outer, JsonObject settings, string path, string middle, bool nested)
    {
        AddJson(outer, settings);
        outer.AddInMemoryCollection([Pair($"{path}:lower", "lower-member")]);
        IConfigurationBuilder upper = nested ? new ConfigurationBuilder() : outer;
        upper.AddInMemoryCollection([Pair(path, middle)]);
        upper.AddInMemoryCollection([Pair($"{path}:0", "upper-member")]);
        if (nested)
        {
            outer.AddConfiguration(((ConfigurationBuilder)upper).Build());
        }
    }

    /// <summary>
    /// A chained source that cannot be expanded (an overlay over a section of another configuration) cannot show its
    /// layers, so it is refused if it supplies anything at or below <c>Roles</c>, <c>WriteRoles</c>, <c>Auth</c> or
    /// <c>WriteAuth</c>: a value, an explicit <c>null</c>, an empty value or an empty parent marker. The message names the
    /// node and the supported route, never a value.
    /// </summary>
    [Theory]
    [InlineData("Federation:Host:Roles", "Federation:Host:Roles:Other.Reader:0", "Patient", false)]
    [InlineData("Federation:Host:Roles", "Federation:Host:Roles", null, false)]
    [InlineData("Federation:Host:Roles", "Federation:Host:Roles", "", false)]
    [InlineData("Federation:Host:Roles", "Federation:Host:Roles:Federation.Reader", "", false)]
    [InlineData("Federation:Host:WriteRoles", "Federation:Host:WriteRoles:Other.Writer:0", "Patient", true)]
    [InlineData("Federation:Shards:0:Auth", "Federation:Shards:0:Auth:Resource", "https://fhir.example", false)]
    [InlineData("Federation:Shards:0:Auth", "Federation:Shards:0:Auth", null, false)]
    [InlineData("Federation:Shards:0:Auth", "Federation:Shards:0:Auth", "", false)]
    [InlineData("Federation:Shards:0:Auth", "Federation:Shards:0:Auth:ClientId", null, false)]
    [InlineData("Federation:Shards:0:WriteAuth", "Federation:Shards:0:WriteAuth:ClientId", "overlay-writer-7a2c", true)]
    public async Task ASectionOverlaySupplyingAGrantOrCredential_IsRefused(string node, string key, string? value, bool writes)
    {
        ArgumentNullException.ThrowIfNull(key);
        Exception? failure = await TryStartAsync((outer, settings) => AddSectionOverlay(outer, settings, key, value), writes: writes);

        failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe(
            $"{node}: grants and credentials must come from a root or directly added configuration source, not a section overlay "
            + "(AddConfiguration over a section); add them directly or chain the root instead.");
        if (!string.IsNullOrEmpty(value))
        {
            failure.ToString().ShouldNotContain(value);
        }
    }

    /// <summary>
    /// A section overlay under a shard row whose key is not a decimal index never reaches the overlay diagnostic, which
    /// names the path: the row is refused by the shard-list check, which never echoes a key, so key text (here with a line
    /// break and a secret-looking value) never appears in the startup failure (#95).
    /// </summary>
    [Fact]
    public async Task ASectionOverlayUnderAMalformedShardKey_DoesNotEchoTheKey()
    {
        const string Key = "not-an-index\nsecret-like-9c0e";
        Exception? failure = await TryStartAsync((outer, settings) => AddSectionOverlay(outer, settings, $"Federation:Shards:{Key}:Auth:Resource", "https://fhir.example"));

        failure.ShouldNotBeNull();
        failure.ToString().ShouldNotContain("not-an-index");
        failure.ToString().ShouldNotContain("secret-like-9c0e");
        failure.Message.ShouldContain("Federation:Shards");
    }

    /// <summary>
    /// A section overlay may supply any other setting. With writes off, <c>WriteRoles</c> and <c>WriteAuth</c> keep the
    /// presence-only rule: an overlay supplying them is neither read nor refused.
    /// </summary>
    [Theory]
    [InlineData("Federation:Limits:MaxPageSize", "50")]
    [InlineData("Federation:Host:WriteRoles:Other.Writer:0", "Patient")]
    [InlineData("Federation:Shards:0:WriteAuth:ClientId", "overlay-writer-7a2c")]
    public async Task ASectionOverlaySupplyingOtherSettings_Starts(string key, string value)
    {
        Exception? failure = await TryStartAsync((outer, settings) => AddSectionOverlay(outer, settings, key, value));

        failure.ShouldBeNull();
    }

    /// <summary>
    /// The stock builder's own sources (the JSON files, environment variables, command line and any user secrets) are all
    /// sources the layering rule can see: none is a chained configuration that is not a root, and grants and credentials
    /// supplied from them start.
    /// </summary>
    [Fact]
    public async Task TheStockBuilderSources_AllExpand_AndAreNeverRefused()
    {
        WebApplicationBuilder stock = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = ["--Federation:Limits:MaxPageSize=50"],
            EnvironmentName = "Development",
        });
        Unexpandable((IConfigurationRoot)stock.Configuration).ShouldBeEmpty("every chained source in the stock builder is a root");

        Exception? failure = await TryStartAsync(
            (outer, settings) => AddJson(outer, settings),
            args: [$"--Federation:Host:Roles:Command.Reader:0=Patient", "--Federation:Shards:0:Auth:Resource=https://fhir.example"]);

        failure.ShouldBeNull();

        static List<IConfigurationProvider> Unexpandable(IConfigurationRoot root) =>
        [
            .. root.Providers.SelectMany(provider => provider switch
            {
                ChainedConfigurationProvider { Configuration: IConfigurationRoot inner } => Unexpandable(inner),
                ChainedConfigurationProvider chained => [chained],
                _ => [],
            }),
        ];
    }

    // The scripted host's settings as JSON, then an overlay over a section of another configuration supplying one setting.
    private static void AddSectionOverlay(IConfigurationBuilder outer, JsonObject settings, string key, string? value)
    {
        AddJson(outer, settings);
        outer.AddConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection([KeyValuePair.Create($"Wrapper:{key}", value)])
            .Build()
            .GetSection("Wrapper"));
    }

    private static void AddJson(IConfigurationBuilder builder, JsonObject json) =>
        builder.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json.ToJsonString())));

    // A seeded host whose configuration the test composes from the scripted host's settings (with writes on or off), as JSON.
    private static async Task<Exception?> TryStartAsync(Action<IConfigurationBuilder, JsonObject> compose, bool writes = false, string[]? args = null)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, writes);
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(args ?? []);
            builder.WebHost.UseTestServer();
            compose(builder.Configuration, Json(setup.Settings));
            builder.Services.AddSingleton(TestSpecifications.R4);
            builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
            builder.Services.AddSingleton(setup.Capabilities!);
            builder.AddPrimarySearch();
            await using WebApplication host = builder.Build();
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
            return null;
        }
        catch (Exception failure) when (failure is InvalidOperationException or Microsoft.Extensions.Options.OptionsValidationException)
        {
            return failure;
        }
    }

    private static IEnumerable<KeyValuePair<string, string?>> Settings(params (string Key, string Value)[] extra) =>
    [
        KeyValuePair.Create("Federation:Host:PublicBaseUrl", (string?)"https://fhir.example.test/federation"),
        KeyValuePair.Create("Federation:Host:Authority", (string?)"https://login.example.test/tenant"),
        KeyValuePair.Create("Federation:Host:Issuer", (string?)"https://login.example.test/tenant/v2.0"),
        KeyValuePair.Create("Federation:Host:Audience", (string?)"api://federation"),
        .. extra.Select(e => KeyValuePair.Create(e.Key, (string?)e.Value)),
    ];

    private static JsonObject Override(string section, JsonObject value) => new() { ["Federation"] = new JsonObject { [section] = value } };

    private static async Task<Exception> StartFailureAsync(JsonObject overrideRoot, bool writes) =>
        await Should.ThrowAsync<Exception>(async () =>
        {
            await using WebApplication host = Build(overrideRoot, writes);
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
        });

    private static KeyValuePair<string, string?> Pair(string key, string? value) => KeyValuePair.Create(key, value);

    // A seeded host whose settings are two JSON sources: the scripted host's settings, then the override above them, and,
    // when given, an in-memory source above both.
    private static WebApplication Build(JsonObject overrideRoot, bool writes, IEnumerable<KeyValuePair<string, string?>>? top = null)
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, writes);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(Json(setup.Settings).ToJsonString())));
        builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(overrideRoot.ToJsonString())));
        if (top is not null)
        {
            builder.Configuration.AddInMemoryCollection(top);
        }
        builder.Services.AddSingleton(TestSpecifications.R4);
        builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
        builder.Services.AddSingleton(setup.Capabilities!);
        builder.AddPrimarySearch();
        return builder.Build();
    }

    private static JsonObject Json(Dictionary<string, string?> settings)
    {
        var root = new JsonObject();
        foreach ((string key, string? value) in settings.Where(s => s.Key.StartsWith("Federation:", StringComparison.Ordinal) && s.Value is not null))
        {
            string[] segments = key.Split(':');
            JsonObject node = root;
            foreach (string segment in segments[..^1])
            {
                if (node[segment] is not JsonObject child)
                {
                    child = [];
                    node[segment] = child;
                }

                node = child;
            }

            node[segments[^1]] = value;
        }

        return root;
    }
}
