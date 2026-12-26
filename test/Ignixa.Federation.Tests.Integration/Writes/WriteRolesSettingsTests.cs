using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Identity;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// <c>Federation:Host:WriteRoles</c> read by the host's policy copy (<see cref="FederationPolicy.Capture"/>) from an
/// in-memory configuration, which can express shapes that neither a JSON file nor the test host's setting channel can:
/// here, a type entry with both a value and nested settings.
/// </summary>
public sealed class WriteRolesSettingsTests
{
    private const string Role = "Federation:Host:WriteRoles:Federation.Writer";

    [Fact]
    public void AWellFormedWriteRole_GrantsItsTypes()
    {
        FederationPolicy policy = Capture(writes: true, (Role + ":0", "Patient"), (Role + ":1", "Observation"));

        policy.Failures.ShouldBeEmpty();
        policy.Writes.RoleGrants["Federation.Writer"].ShouldBe([ResourceType.Parse("Patient"), ResourceType.Parse("Observation")]);
    }

    /// <summary>
    /// A type entry is a single value. One that also has nested settings would grant its value and silently ignore the
    /// rest, so with writes enabled it fails startup naming only the path, and echoes neither the value nor the nested keys.
    /// </summary>
    [Theory]
    [InlineData("x", "y")]
    [InlineData("0", "Observation")]
    [InlineData("resourceType", "Patient")]
    public void WithWritesEnabled_ATypeEntryWithNestedSettings_IsRefused(string nestedKey, string nestedValue)
    {
        FederationPolicy policy = Capture(writes: true, (Role + ":0", "Patient"), ($"{Role}:0:{nestedKey}", nestedValue));

        policy.Failures.ShouldBe(["Federation:Host:WriteRoles is missing or invalid."]);
        policy.Writes.Enabled.ShouldBeFalse();
    }

    /// <summary>A type index is ASCII digits only: one with a NUL before or after the digits is not an index.</summary>
    [Theory]
    [InlineData("0\u0000")]
    [InlineData("\u00000")]
    [InlineData("\u0660")]
    public void WithWritesEnabled_ATypeIndexThatIsNotAsciiDigits_IsRefused(string index)
    {
        Capture(writes: true, ($"{Role}:{index}", "Patient")).Failures.ShouldBe(["Federation:Host:WriteRoles is missing or invalid."]);
    }

    /// <summary>Two type indexes with the same number (<c>1</c> and <c>01</c>) would sort in either order, so they are refused.</summary>
    [Fact]
    public void WithWritesEnabled_ARepeatedTypeIndex_IsRefused()
    {
        Capture(writes: true, (Role + ":1", "Patient"), (Role + ":01", "Observation"))
            .Failures.ShouldBe(["Federation:Host:WriteRoles is missing or invalid."]);
    }

    [Fact]
    public void WithWritesEnabled_ANestedEntryAmongValidOnes_IsRefused()
    {
        Capture(writes: true, (Role + ":0", "Patient"), (Role + ":1", "Observation"), (Role + ":1:x", "y"))
            .Failures.ShouldBe(["Federation:Host:WriteRoles is missing or invalid."]);
    }

    /// <summary>The check is write-only: with writes off, the same shape is not read at all.</summary>
    [Fact]
    public void WithWritesDisabled_ATypeEntryWithNestedSettings_IsIgnored()
    {
        FederationPolicy policy = Capture(writes: false, (Role + ":0", "Patient"), (Role + ":0:x", "y"));

        policy.Failures.ShouldBeEmpty();
        policy.Writes.Enabled.ShouldBeFalse();
        policy.Writes.RoleGrants.ShouldBeEmpty();
    }

    /// <summary>
    /// A host section with an empty value and no children is present, as in v1, so its missing read settings fail startup;
    /// a provider that also reports the parent as empty alongside a lone <c>WriteRoles</c> child is not a read host.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEmptyHostValue_IsARequiredReadHost_UnlessItHoldsOnlyWriteRoles(bool writes)
    {
        IConfiguration empty = Config(writes, ("Federation:Host", ""));
        IConfiguration onlyWriteRoles = Config(writes, ("Federation:Host", ""), (Role + ":0", "Patient"));

        Should.Throw<InvalidOperationException>(() => SearchHostSettings.Read(empty))
            .Message.ShouldBe("Federation:Host:PublicBaseUrl is missing or invalid.");
        SearchHostSettings.Read(onlyWriteRoles).ShouldBeNull();
    }

    private static IConfiguration Config(bool writes, params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            values.Select(v => KeyValuePair.Create(v.Key, (string?)v.Value))
                .Append(KeyValuePair.Create("Federation:Writes:Enabled", (string?)(writes ? "true" : "false")))).Build();

    private static FederationPolicy Capture(bool writes, params (string Key, string Value)[] writeRoles)
    {
        var values = new Dictionary<string, string?>
        {
            ["Federation:Host:PublicBaseUrl"] = "https://fhir.example.test/federation",
            ["Federation:Host:Authority"] = "https://login.example.test/tenant",
            ["Federation:Host:Issuer"] = "https://login.example.test/tenant/v2.0",
            ["Federation:Host:Audience"] = "api://federation",
            ["Federation:Host:Roles:Federation.Reader:0"] = "Patient",
            ["Federation:Writes:Enabled"] = writes ? "true" : "false",
        };
        foreach ((string key, string value) in writeRoles)
        {
            values[key] = value;
        }

        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return FederationPolicy.Capture(configuration, BuilderCaptures.None with { Host = SearchHostSettings.Read(configuration) });
    }
}
