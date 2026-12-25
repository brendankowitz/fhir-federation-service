using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Identity;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// <c>Federation:Host:WriteRoles</c> read directly from an in-memory configuration, which can express shapes that neither
/// a JSON file nor the test host's setting channel can: here, a type entry with both a value and nested settings.
/// </summary>
public sealed class WriteRolesSettingsTests
{
    private const string Role = "Federation:Host:WriteRoles:Federation.Writer";

    [Fact]
    public void AWellFormedWriteRole_GrantsItsTypes()
    {
        SearchHostSettings settings = Read(writes: true, (Role + ":0", "Patient"), (Role + ":1", "Observation")).ShouldNotBeNull();

        settings.WriteRoleGrants["Federation.Writer"].ShouldBe([ResourceType.Parse("Patient"), ResourceType.Parse("Observation")]);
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
        InvalidOperationException failure = Should.Throw<InvalidOperationException>(
            () => Read(writes: true, (Role + ":0", "Patient"), ($"{Role}:0:{nestedKey}", nestedValue)));

        failure.Message.ShouldBe("Federation:Host:WriteRoles is missing or invalid.");
    }

    /// <summary>A type index is ASCII digits only: one with a NUL before or after the digits is not an index.</summary>
    [Theory]
    [InlineData("0\u0000")]
    [InlineData("\u00000")]
    [InlineData("\u0660")]
    public void WithWritesEnabled_ATypeIndexThatIsNotAsciiDigits_IsRefused(string index)
    {
        Should.Throw<InvalidOperationException>(() => Read(writes: true, ($"{Role}:{index}", "Patient")))
            .Message.ShouldBe("Federation:Host:WriteRoles is missing or invalid.");
    }

    [Fact]
    public void WithWritesEnabled_ANestedEntryAmongValidOnes_IsRefused()
    {
        Should.Throw<InvalidOperationException>(
            () => Read(writes: true, (Role + ":0", "Patient"), (Role + ":1", "Observation"), (Role + ":1:x", "y")))
            .Message.ShouldBe("Federation:Host:WriteRoles is missing or invalid.");
    }

    /// <summary>The check is write-only: with writes off, the same shape is not read at all.</summary>
    [Fact]
    public void WithWritesDisabled_ATypeEntryWithNestedSettings_IsIgnored()
    {
        SearchHostSettings settings = Read(writes: false, (Role + ":0", "Patient"), (Role + ":0:x", "y")).ShouldNotBeNull();

        settings.WritesEnabled.ShouldBeFalse();
        settings.WriteRoleGrants.ShouldBeEmpty();
    }

    private static SearchHostSettings? Read(bool writes, params (string Key, string Value)[] writeRoles)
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

        return SearchHostSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }
}
