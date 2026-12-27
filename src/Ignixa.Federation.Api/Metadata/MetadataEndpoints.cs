using Ignixa.Federation.Api.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ignixa.Federation.Api.Reads;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Search;
using Ignixa.Specification.ValueSets.Normative;

namespace Ignixa.Federation.Api.Metadata;

internal static partial class MetadataEndpoints
{
    private const string SoftwareName = "Ignixa Federation";

    // The release component of the host build's version; any +build metadata (such as a source revision) is not published.
    internal static readonly string? SoftwareVersion = PublishedVersion(typeof(MetadataEndpoints).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static void MapFederatedMetadata(this WebApplication app)
    {
        if (app.Services.GetService<SearchHostSettings>() is null)
        {
            app.MapGet("/metadata", () => SearchOutcome.Unavailable("Federation capabilities are not configured on this host."))
                .WithMetadata(new FederationRoute("metadata"));
            return;
        }

        PrimarySearchState state = app.Services.GetRequiredService<PrimarySearchState>();
        app.MapGet("/metadata", (HttpRequest request) =>
        {
            // Capture the view once; with none, refuse before looking at the request.
            if (state.Current is not { } ready)
            {
                return SearchOutcome.Unavailable(PrimarySearchState.NotReady);
            }

            if (request.Query.TryGetValue("_format", out var format))
            {
                if (format.Count != 1)
                {
                    return SearchOutcome.Invalid("Supply at most one _format value.");
                }

                // Query decoding turns an unescaped '+' into a space, as on the search routes.
                if (format[0] is not ("json" or "application/json" or "application/fhir+json" or "application/fhir json"))
                {
                    return SearchOutcome.NotSupported(StatusCodes.Status415UnsupportedMediaType, "Only JSON is supported.");
                }
            }

            return Results.Bytes(ready.Statement, "application/fhir+json; charset=utf-8");
        }).WithMetadata(new FederationRoute("metadata"));
    }

    /// <summary>
    /// The version <c>/metadata</c> publishes for an assembly informational version: the release component (major, minor,
    /// patch and any prerelease) of a valid SemVer 2.0.0 version, without its <c>+</c> build metadata, which can carry a
    /// source revision or a downstream build's private identifiers. Telemetry keeps the full value.
    /// </summary>
    /// <param name="informational">The informational version, or <see langword="null"/>.</param>
    /// <returns>The release component, or <see langword="null"/> when the text is not a valid SemVer version.</returns>
    internal static string? PublishedVersion(string? informational)
    {
        Match match = informational is null ? Match.Empty : SemanticVersion().Match(informational);
        return match.Success ? match.Groups["release"].Value : null;
    }

    /// <summary>Writes <c>CapabilityStatement.software</c>: the gateway's name and, when one is publishable, its version.</summary>
    /// <param name="json">The writer, positioned inside the statement object.</param>
    /// <param name="version">The published version (<see cref="PublishedVersion"/>), or <see langword="null"/> to omit it.</param>
    internal static void WriteSoftware(Utf8JsonWriter json, string? version)
    {
        json.WriteStartObject("software");
        json.WriteString("name", SoftwareName);
        if (version is not null)
        {
            json.WriteString("version", version);
        }

        json.WriteEndObject();
    }

    // SemVer 2.0.0 (https://semver.org), ASCII only: numeric identifiers without leading zeros, and build metadata that is
    // validated but never captured into the published release component.
    [GeneratedRegex(
        @"\A(?<release>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)"
        + @"(?:-(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?)"
        + @"(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex SemanticVersion();

    /// <summary>Writes the CapabilityStatement for a view.</summary>
    /// <param name="publicBase">The public base URL the statement names.</param>
    /// <param name="publishedAt">The statement's date.</param>
    /// <param name="resources">The resources the view supports.</param>
    /// <param name="proxiedReads">The shared eligibility; a resource is given the <c>read</c> interaction exactly when it serves the type.</param>
    /// <param name="executesReverseIncludes">Whether the prepared search executes the view's admitted reverse includes.</param>
    /// <param name="specification">The view's search specification.</param>
    /// <returns>The serialized statement.</returns>
    internal static byte[] WriteStatement(
        string publicBase,
        DateTimeOffset publishedAt,
        IReadOnlyList<ResourceSearchSupport> resources,
        ProxiedReads proxiedReads,
        bool executesReverseIncludes,
        IFederationSearchSpecification specification)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("resourceType", "CapabilityStatement");
            json.WriteString("status", "active");
            json.WriteString("date", publishedAt);
            json.WriteString("kind", "instance");
            WriteSoftware(json, SoftwareVersion);
            json.WriteStartObject("implementation");
            json.WriteString("description", SoftwareName);
            json.WriteString("url", publicBase);
            json.WriteEndObject();
            json.WriteString("fhirVersion", specification.PublishedVersion);
            json.WriteStartArray("format");
            json.WriteStringValue("json");
            json.WriteEndArray();
            json.WriteStartArray("rest");
            json.WriteStartObject();
            json.WriteString("mode", "server");
            if (resources.Count != 0)
            {
                json.WriteStartArray("resource");
                foreach (ResourceSearchSupport resource in resources)
                {
                    WriteResource(json, resource, proxiedReads, executesReverseIncludes);
                }

                json.WriteEndArray();
            }

            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteResource(
        Utf8JsonWriter json, ResourceSearchSupport resource, ProxiedReads proxiedReads, bool executesReverseIncludes)
    {
        json.WriteStartObject();
        json.WriteString("type", resource.Type.Value);
        // The planner can admit features that the current host does not execute.
        json.WriteStartArray("interaction");
        if (proxiedReads.Serves(resource.Type))
        {
            json.WriteStartObject();
            json.WriteString("code", "read");
            json.WriteEndObject();
        }

        json.WriteStartObject();
        json.WriteString("code", "search-type");
        json.WriteEndObject();
        json.WriteEndArray();

        // FHIR R4 orders CapabilityStatement.rest.resource as interaction, searchInclude, searchRevInclude, searchParam. The
        // explicit values are exactly those the planner admits, which the route executes; forward includes need no resolver.
        WriteStrings(json, "searchInclude", resource.SearchIncludes);
        if (executesReverseIncludes)
        {
            WriteStrings(json, "searchRevInclude", resource.SearchRevIncludes);
        }

        if (resource.Parameters.Count != 0)
        {
            json.WriteStartArray("searchParam");
            foreach (SearchParameterSupport parameter in resource.Parameters)
            {
                json.WriteStartObject();
                json.WriteString("name", parameter.Code);
                json.WriteString("definition", parameter.Definition);
                json.WriteString("type", ParameterTypeCode(parameter.Type));
                json.WriteEndObject();
            }

            json.WriteEndArray();
        }

        json.WriteEndObject();
    }

    private static void WriteStrings(Utf8JsonWriter json, string name, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        json.WriteStartArray(name);
        foreach (string value in values)
        {
            json.WriteStringValue(value);
        }

        json.WriteEndArray();
    }

    private static string ParameterTypeCode(SearchParamType type) => type switch
    {
        SearchParamType.Number => "number",
        SearchParamType.Date => "date",
        SearchParamType.String => "string",
        SearchParamType.Token => "token",
        SearchParamType.Reference => "reference",
        SearchParamType.Composite => "composite",
        SearchParamType.Quantity => "quantity",
        SearchParamType.Uri => "uri",
        SearchParamType.Special => "special",
        _ => throw new InvalidOperationException("The published search parameter has no type code."),
    };
}
