namespace Ignixa.Federation.Tests.BackendContracts;

/// <summary>The pinned Microsoft FHIR Server R4 image and how it runs against the fixture's private SQL Server.</summary>
internal static class MicrosoftFhirServerImage
{
    // Source: microsoft/fhir-server release/5.2.84, commit 2a67597a015b957066822b0d54f2ccc46971c14e.
    public const string Image =
        "mcr.microsoft.com/healthcareapis/r4-fhir-server:5.2.84@sha256:6f2798229c7f9f987909475c7ed99b1ddd87d30a08c55520f475f8a58c5c75f1";

    /// <summary>The port the server listens on inside the container.</summary>
    public const ushort Port = 8080;

    /// <summary>
    /// The server's environment: SQL Server storage with schema creation, security off, listening on <see cref="Port"/>
    /// with the given scheme. An <c>https</c> listener also needs a Kestrel default certificate from the caller.
    /// </summary>
    public static Dictionary<string, string> Environment(string sqlPassword, string scheme = "http") => new(StringComparer.Ordinal)
    {
        ["DataStore"] = "SqlServer",
        ["SqlServer__ConnectionString"] =
            $"Server={FhirSqlContainers.SqlAlias},1433;Initial Catalog=FHIR;Persist Security Info=False;User ID=sa;Password={sqlPassword};" +
            "MultipleActiveResultSets=False;Connection Timeout=30;TrustServerCertificate=true",
        ["SqlServer__AllowDatabaseCreation"] = "true",
        ["SqlServer__Initialize"] = "true",
        ["SqlServer__SchemaOptions__AutomaticUpdatesEnabled"] = "true",
        ["FhirServer__Security__Enabled"] = "false",

        // SecurityProvider requires a non-null Authority even with security off. The value is never contacted because
        // discovery only runs when security is on.
        ["FhirServer__Security__Authentication__Authority"] = "https://security-disabled.invalid",
        ["ASPNETCORE_URLS"] = $"{scheme}://+:{Port}",
    };
}
