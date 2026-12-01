using Ignixa.Federation.Api.Reads;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The public interactions the federation refuses (design spec §5): <c>501</c> for system and shard-scoped search,
/// versioned reads, history and operations, and <c>405</c> for writes.
/// </summary>
/// <remarks>
/// Every route is explicit and fixed. A refusal needs no search state, so it carries no search marker: it starts no budget,
/// needs no authentication and answers the same on a cold or unconfigured host. The shard alias is only a path
/// segment; it is never looked up. Constraints keep each route to its FHIR grammar, so a request off that grammar is
/// still a 404. The methods a path serves are those mapped for it, whether it answers or refuses as not implemented; the
/// <c>Allow</c> header of a <c>405</c> names them.
/// </remarks>
internal static class UnsupportedInteractions
{
    private const string SearchRefused = "System and shard-scoped search is not supported by this host.";
    private const string HistoryRefused = "Versioned reads and history are not supported by this host.";
    private const string OperationRefused = "Operations are not supported by this host.";
    private const string WriteRefused = "This host is read-only: it does not create, update or delete resources.";

    private static readonly string[] Writes = ["POST", "PUT", "PATCH", "DELETE"];

    /// <summary>A FHIR operation name segment: <c>$</c> then a code.</summary>
    private const string Operation = "{operation:regex(^\\$[A-Za-z][A-Za-z0-9-]*$)}";

    private const string Type = "{type:" + ResourceTypeRouteConstraint.Name + "}";
    private const string Id = "{id:" + ResourceIdRouteConstraint.Name + "}";
    private const string VersionId = "{versionId:" + ResourceIdRouteConstraint.Name + "}";

    /// <summary>Maps the refused interactions on the federation base and on each owner-qualified base.</summary>
    /// <param name="app">The built application.</param>
    /// <returns>The same application.</returns>
    public static WebApplication MapUnsupportedInteractions(this WebApplication app)
    {
        // The unqualified base is [base]; the owner-qualified base is [base]/shards/{alias}.
        foreach (string root in new[] { string.Empty, "/shards/{alias}" })
        {
            // A system search is GET [base]?_type=…. Every other request to the root, whatever its method, is nothing, as before.
            app.Map(root.Length == 0 ? "/" : root, (HttpRequest request) =>
                HttpMethods.IsGet(request.Method) && request.Query.ContainsKey("_type")
                    ? NotImplemented(SearchRefused)
                    : Results.NotFound());

            app.MapGet(root + "/_history", () => NotImplemented(HistoryRefused));
            app.MapPost(root + "/_search", () => NotImplemented(SearchRefused));
            MapOperation(app, root + "/" + Operation);

            app.MapGet(root + "/" + Type + "/_history", () => NotImplemented(HistoryRefused));
            MapOperation(app, root + "/" + Type + "/" + Operation);

            app.MapGet(root + "/" + Type + "/" + Id + "/_history", () => NotImplemented(HistoryRefused));
            app.MapGet(root + "/" + Type + "/" + Id + "/_history/" + VersionId, () => NotImplemented(HistoryRefused));
            MapOperation(app, root + "/" + Type + "/" + Id + "/" + Operation);

            // [type] and [type]/[id] are served by GET only, so a write is refused whichever base it names.
            app.MapMethods(root + "/" + Type, Writes, MethodNotAllowed("GET"));
            app.MapMethods(root + "/" + Type + "/" + Id, Writes, MethodNotAllowed("GET"));

            // These literal siblings of [type] and [type]/[id] must answer a write themselves. Left to routing, a write
            // that the constrained write routes above also match is a 404, whatever the sibling serves.
            app.MapMethods(root + "/" + Type + "/_search", ["PUT", "PATCH", "DELETE"], MethodNotAllowed("POST"));
        }

        app.MapMethods("/metadata", Writes, MethodNotAllowed("GET"));

        // Only the owner-qualified base needs its type search refused; the unqualified one is the federated search.
        app.MapGet("/shards/{alias}/" + Type, () => NotImplemented(SearchRefused));
        app.MapPost("/shards/{alias}/" + Type + "/_search", () => NotImplemented(SearchRefused));
        return app;
    }

    private static void MapOperation(WebApplication app, string pattern) =>
        app.MapMethods(pattern, ["GET", "POST"], () => NotImplemented(OperationRefused));

    private static IResult NotImplemented(string diagnostics) =>
        SearchOutcome.NotSupported(StatusCodes.Status501NotImplemented, diagnostics);

    private static Func<HttpContext, IResult> MethodNotAllowed(string allow) => http =>
    {
        http.Response.Headers.Allow = allow;
        return SearchOutcome.NotSupported(StatusCodes.Status405MethodNotAllowed, WriteRefused);
    };
}
