namespace Ignixa.Federation.Tests.ContainerOracle;

/// <summary>The pinned Ignixa FHIR image and how it runs one tenant on the fixture's private SQL Server.</summary>
internal static class IgnixaFhirServerImage
{
    // ghcr.io/brendankowitz/ignixa-fhir:main-2f07ac8, the image of commit 2f07ac88d655b3e8e87d41c39f6c2b4039b5a8d7 (the
    // pinned Ignixa commit), pinned by its index digest. The catalog pins its identity as Ignixa-image-2f07ac88.
    public const string Image =
        "ghcr.io/brendankowitz/ignixa-fhir@sha256:ccd7d7ddaee94c9b6c3d9ba53c6123d8746e5a10eeb6b9bc6557b412f4b3060a";

    /// <summary>The port the server listens on inside the container.</summary>
    public const ushort Port = 8080;

    /// <summary>The tenant the prototype federates, as in every native run.</summary>
    public const string TenantPath = "/tenant/1";

    /// <summary>
    /// The upstream compose settings (Development, which allows a password connection string and provisions the schema;
    /// tenant 1 on SQL Server), served over HTTPS with the caller's Kestrel certificate, authorization off as in the native
    /// runs, and its own database so two servers can share one SQL Server.
    /// </summary>
    public static Dictionary<string, string> Environment(string sqlPassword, string database, IReadOnlyDictionary<string, string> kestrel)
    {
        var environment = new Dictionary<string, string>(kestrel, StringComparer.Ordinal)
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["ASPNETCORE_URLS"] = $"https://+:{Port}",
            ["AllowedHosts"] = "*",
            ["Authorization__Enabled"] = "false",
            ["Tenants__Configurations__1__Storage__Type"] = "SqlServer",
            ["Tenants__Configurations__1__Storage__ConnectionString"] =
                $"Server={Ignixa.Federation.Tests.BackendContracts.FhirSqlContainers.SqlAlias},1433;Database={database};User Id=sa;Password={sqlPassword};TrustServerCertificate=True;",
        };
        return environment;
    }
}
