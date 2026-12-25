using System.Text.RegularExpressions;
using Ignixa.Federation.Core.Identity;
using Microsoft.Net.Http.Headers;

namespace Ignixa.Federation.Api.Search;

/// <summary>
/// The public interactions the federation refuses (design spec §5): <c>501</c> for system and shard-scoped search,
/// batch and transaction, versioned reads, history and operations, and <c>405</c> for writes.
/// </summary>
/// <remarks>
/// <para>
/// A refusal is answered before routing, from the request line alone. It needs no search state, so it carries no search
/// marker: it starts no budget, needs no authentication and answers the same on a cold or unconfigured host. The shard
/// alias is only a path segment; it is never looked up. A request that is not exactly one of these FHIR interactions,
/// with a lexically valid type, id and version, is not ours to answer: it falls through untouched to the host's own
/// routes, so it keeps the status, <c>Allow</c> header and empty body it has always had. Refusals are deliberately not
/// mapped as endpoints. The framework rejects the method of a path <i>shape</i> before it evaluates route constraints,
/// so an extra constrained endpoint would turn the <c>405</c> or <c>404</c> of an unrelated path into something else.
/// </para>
/// <para>
/// The <c>Allow</c> header of a <c>405</c> names the methods that FHIR path serves. With
/// <see cref="Writes.WriteSettings.Enabled"/> in the host's <see cref="FederationPolicy"/> (vNext V1) the owner-qualified create, update and delete are let through
/// to their routes, and the other write methods on those paths name them: <c>GET, POST</c> on
/// <c>shards/{alias}/[type]</c>, <c>GET, PUT, DELETE</c> on <c>shards/{alias}/[type]/[id]</c>. The alias is still never
/// looked up here, so this names what the path shape serves; a shard without a write credential refuses with
/// <c>Allow: GET</c> only after authentication, so an anonymous caller cannot learn which owners accept writes.
/// Unqualified writes stay refused: they cannot name an owner.
/// </para>
/// </remarks>
internal static partial class UnsupportedInteractions
{
    private const string SearchRefused = "System and shard-scoped search is not supported by this host.";
    private const string HistoryRefused = "Versioned reads and history are not supported by this host.";
    private const string OperationRefused = "Operations are not supported by this host.";
    private const string BundleRefused = "Batch and transaction are not supported by this host.";
    private const string WriteRefused = "This host is read-only: it does not create, update or delete resources.";
    private const string MethodRefused = "This method is not supported on this path; writes are owner-qualified, at /shards/{alias}.";

    /// <summary>Starts answering the refused interactions ahead of routing, authentication and every other middleware.</summary>
    /// <param name="app">The built application.</param>
    /// <returns>The same application.</returns>
    public static WebApplication UseUnsupportedInteractions(this WebApplication app)
    {
        bool writes = app.Services.GetService<FederationPolicy>()?.Writes.Enabled == true;
        app.Use(async (http, next) =>
        {
            if (Refuse(http, writes) is { } refusal)
            {
                await refusal.ExecuteAsync(http);
            }
            else
            {
                await next(http);
            }
        });
        return app;
    }

    /// <summary>A FHIR operation name segment: <c>$</c> then a code.</summary>
    [GeneratedRegex("^\\$[A-Za-z][A-Za-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex OperationName();

    private static IResult? Refuse(HttpContext http, bool writes)
    {
        // The health routes match their path case-insensitively, whatever follows, so a spelling like /Health/live, which is
        // also a lexically valid type and id, belongs to them and is never read as a write or a read of a resource.
        if (http.Request.Path.StartsWithSegments(HealthPaths.Live, StringComparison.OrdinalIgnoreCase)
            || http.Request.Path.StartsWithSegments(HealthPaths.Ready, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (!TrySplit(http.Request.Path.Value, out string[] segments))
        {
            return null;
        }

        // The unqualified base is [base]; the owner-qualified base is [base]/shards/{alias}.
        bool qualified = segments.Length >= 2 && Is(segments[0], "shards");
        ReadOnlySpan<string> path = qualified ? segments.AsSpan(2) : segments;
        string method = http.Request.Method;
        bool get = HttpMethods.IsGet(method);
        bool post = HttpMethods.IsPost(method);
        bool write = post || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);
        bool operation = get || post;
        bool qualifiedWrites = writes && qualified;

        switch (path.Length)
        {
            case 0:
                // A system search is GET [base]?_type=…. A FHIR JSON POST to the unqualified base is a batch or transaction,
                // refused from the request line and headers alone: the body is neither read nor parsed. A body declared empty
                // (Content-Length: 0) carries no Bundle, so it is not that interaction; an unknown length (chunked) may, and is
                // refused. Every other request to the base is nothing, as before.
                if (get)
                {
                    return http.Request.Query.ContainsKey("_type") ? NotImplemented(SearchRefused) : null;
                }

                return post && !qualified && http.Request.ContentLength is not 0 && IsFhirJson(http.Request.ContentType)
                    ? NotImplemented(BundleRefused)
                    : null;
            case 1:
                string single = path[0];
                if (Is(single, "_history"))
                {
                    return get ? NotImplemented(HistoryRefused) : null;
                }

                if (Is(single, "_search"))
                {
                    return post ? NotImplemented(SearchRefused) : null;
                }

                if (OperationName().IsMatch(single))
                {
                    return operation ? NotImplemented(OperationRefused) : null;
                }

                // [type] and metadata are served by GET only, so a write is refused whichever base it names.
                if (qualified && get && IsType(single))
                {
                    return NotImplemented(SearchRefused);
                }

                if (qualifiedWrites && write && IsType(single))
                {
                    return post ? null : MethodNotAllowed(http, "GET, POST", writes);
                }

                return write && (IsType(single) || (!qualified && Is(single, "metadata"))) ? MethodNotAllowed(http, "GET", writes) : null;
            case 2 when IsType(path[0]):
                string second = path[1];
                if (Is(second, "_history"))
                {
                    return get ? NotImplemented(HistoryRefused) : null;
                }

                if (OperationName().IsMatch(second))
                {
                    return operation ? NotImplemented(OperationRefused) : null;
                }

                if (Is(second, "_search"))
                {
                    // Unqualified, POST [type]/_search is the federated search itself.
                    if (post)
                    {
                        return qualified ? NotImplemented(SearchRefused) : null;
                    }

                    return write ? MethodNotAllowed(http, "POST", writes) : null;
                }

                if (qualifiedWrites && write && ResourceId.TryParse(second, out _))
                {
                    return HttpMethods.IsPut(method) || HttpMethods.IsDelete(method) ? null : MethodNotAllowed(http, "GET, PUT, DELETE", writes);
                }

                return write && ResourceId.TryParse(second, out _) ? MethodNotAllowed(http, "GET", writes) : null;
            case 3 when IsType(path[0]) && ResourceId.TryParse(path[1], out _):
                if (Is(path[2], "_history"))
                {
                    return get ? NotImplemented(HistoryRefused) : null;
                }

                return operation && OperationName().IsMatch(path[2]) ? NotImplemented(OperationRefused) : null;
            case 4 when IsType(path[0]) && ResourceId.TryParse(path[1], out _) && Is(path[2], "_history") && ResourceId.TryParse(path[3], out _):
                return get ? NotImplemented(HistoryRefused) : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Splits a request path into its segments, ignoring one trailing slash as routing does. A path with an empty segment
    /// is not a FHIR path.
    /// </summary>
    private static bool TrySplit(string? path, out string[] segments)
    {
        string trimmed = path is { Length: > 0 } ? path[1..] : string.Empty;
        // A single trailing slash is allowed, but not when it is all that follows the leading one: that is //, not /.
        if (trimmed.Length > 1 && trimmed[^1] == '/')
        {
            trimmed = trimmed[..^1];
        }

        segments = trimmed.Length == 0 ? [] : trimmed.Split('/');
        return !segments.Contains(string.Empty);
    }

    private static bool Is(string segment, string literal) => segment.Equals(literal, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the media type, ignoring its parameters and case, is <c>application/fhir+json</c>.</summary>
    private static bool IsFhirJson(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsed)
        && parsed.MediaType.Equals("application/fhir+json", StringComparison.OrdinalIgnoreCase);

    private static bool IsType(string segment) => ResourceType.TryParse(segment, out _);

    private static IResult NotImplemented(string diagnostics) =>
        SearchOutcome.NotSupported(StatusCodes.Status501NotImplemented, diagnostics);

    private static IResult MethodNotAllowed(HttpContext http, string allow, bool writes)
    {
        http.Response.Headers.Allow = allow;
        return SearchOutcome.NotSupported(StatusCodes.Status405MethodNotAllowed, writes ? MethodRefused : WriteRefused);
    }
}
