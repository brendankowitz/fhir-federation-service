using System.Text.Json;
using System.Text.Unicode;
using Ignixa.Federation.Api.Authentication;
using Ignixa.Federation.Api.Authorization;
using Ignixa.Federation.Api.Budgets;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Net.Http.Headers;

namespace Ignixa.Federation.Api.Writes;

/// <summary>
/// Admission of the owner-qualified writes <c>POST [base]/shards/{alias}/[type]</c> and
/// <c>PUT</c>/<c>DELETE [base]/shards/{alias}/[type]/[id]</c> (vNext V1, write placement HTTP contract).
/// </summary>
/// <remarks>
/// <para>
/// <b>Dispatch is disabled.</b> A write is only admitted, never sent: every admitted write answers <c>503</c>
/// <c>transient</c> because the mutation ledger (vNext V4, stream A3) that must claim the <c>Idempotency-Key</c> and
/// journal intent before any network I/O does not exist yet. So this type acquires no credential, builds no shard
/// client and reads no shard's <see cref="ShardDescriptor.WriteAuth"/> beyond its presence.
/// </para>
/// <para>
/// <b>Order.</b> Budget and signing freshness (as for search), authentication, the caller's write grant for the type
/// (independent of its read grants), caller admission (one token and one principal and replica permit, from the bucket
/// searches and reads share; design spec §10.4), the alias (resolved in the configured registry, which alone carries write
/// credentials), the shard's write credential (none: <c>405</c> <c>Allow: GET</c>), the id, the <c>Idempotency-Key</c>,
/// conditional parameters (none is certified, so each is <c>400</c> <c>not-supported</c>), then the body: media type,
/// size, and a JSON object of the route's type whose id, on <c>PUT</c>, is the route id. A cost breach, caller
/// cancellation and the deadline outrank every outcome, as for the proxied read.
/// </para>
/// <para>Thread-safe: immutable after construction.</para>
/// </remarks>
internal sealed class QualifiedWrites
{
    /// <summary>The largest accepted write body. Larger bodies are refused without being buffered.</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    /// <summary>The first buffer for a body of unknown length; it grows only as the body arrives.</summary>
    internal const int InitialBodyBytes = 16 * 1024;

    /// <summary>The refusal every admitted write receives until the ledger exists.</summary>
    public const string LedgerNotConfigured =
        "The write was admitted but not sent: the mutation ledger is not configured, so no write can be dispatched.";

    private const string Scheme = FederationCallerAuthentication.SchemeName;
    private const string JsonMediaType = "application/fhir+json";

    // Every RFC 9110 section 13.1 precondition, and FHIR's conditional create. None is certified, so each is refused.
    private static readonly string[] ConditionalHeaders =
    [
        HeaderNames.IfMatch,
        HeaderNames.IfNoneMatch,
        HeaderNames.IfModifiedSince,
        HeaderNames.IfUnmodifiedSince,
        HeaderNames.IfRange,
        "If-None-Exist",
    ];

    private readonly WriteSettings _writes;
    private readonly ShardRegistry _configured;
    private readonly CallerAdmission _admission;
    private readonly string _issuer;

    /// <summary>Initializes a new instance of the <see cref="QualifiedWrites"/> class.</summary>
    /// <param name="writes">The validated write settings from the host's policy copy, holding the write grants.</param>
    /// <param name="configured">
    /// The registry built from the configured shards, which carries each shard's write credential. It is the registry the
    /// view was certified against (the same <see cref="ShardRegistry.Version"/>), but the view's own copy carries none.
    /// </param>
    /// <param name="admission">The process's caller admission limits, shared with search and the proxied read.</param>
    /// <param name="issuer">The pinned issuer, from which the caller's admission key is read.</param>
    public QualifiedWrites(WriteSettings writes, ShardRegistry configured, CallerAdmission admission, string issuer)
    {
        _writes = writes;
        _configured = configured;
        _admission = admission;
        _issuer = issuer;
    }

    /// <summary>Admits one write and refuses it before dispatch.</summary>
    /// <param name="http">The request.</param>
    /// <param name="alias">The raw alias segment.</param>
    /// <param name="type">The type segment, already accepted by <see cref="ResourceTypeRouteConstraint"/>.</param>
    /// <param name="id">The raw id segment on <c>PUT</c> and <c>DELETE</c>; <see langword="null"/> on <c>POST</c>.</param>
    /// <param name="request">The budget and signing freshness bound established before authentication.</param>
    /// <returns>A refusal: of the request, or of its dispatch.</returns>
    /// <exception cref="OperationCanceledException">The caller aborted the request.</exception>
    public async Task<IResult> WriteAsync(HttpContext http, string alias, string type, string? id, PrimarySearchEndpoints.SearchRequest request)
    {
        RequestBudget budget = request.Budget;
        try
        {
            try
            {
                return await AdmitAsync(http, alias, ResourceType.Parse(type), id, request);
            }
            finally
            {
                budget.Checkpoint();
            }
        }
        catch (RequestTooCostlyException)
        {
            return SearchOutcome.TooCostly();
        }
        catch (RequestDeadlineExceededException)
        {
            http.Response.Headers.Remove(HeaderNames.WWWAuthenticate);
            return SearchOutcome.TimedOut();
        }
    }

    private async Task<IResult> AdmitAsync(HttpContext http, string alias, ResourceType type, string? id, PrimarySearchEndpoints.SearchRequest request)
    {
        AuthenticateResult authentication = await http.AuthenticateAsync(Scheme);
        request.Budget.Checkpoint();
        if (request.CheckSigning() is { } unavailable)
        {
            return unavailable;
        }

        CallerAccess access = CallerAccess.EvaluateWrite(authentication, Scheme, _writes.RoleGrants);
        if (access.FailureStatusCode == StatusCodes.Status401Unauthorized)
        {
            await http.ChallengeAsync(Scheme);
            return SearchOutcome.Error(StatusCodes.Status401Unauthorized, "login", "A valid federation caller token is required.");
        }

        if (access.FailureStatusCode is not null || !access.CanWrite(type))
        {
            return SearchOutcome.Error(StatusCodes.Status403Forbidden, "forbidden", "The caller may not write this resource type.");
        }

        // Admitted under the caller's one budget, shared with searches and reads and keyed as a read is, before anything
        // else about the request is examined or its body read. A denied caller has already been answered and spends nothing.
        if (CallerIdentity.ReadPrincipalKey(_issuer, authentication.Principal!.Identities.Single()) is not { } principal)
        {
            return SearchOutcome.Error(StatusCodes.Status403Forbidden, "forbidden", "The caller may not write this resource type.");
        }

        if (_admission.Admit(http, principal) is { } throttled)
        {
            return throttled;
        }

        if (!ShardAlias.TryParse(alias, out ShardAlias? owner) || !_configured.TryGetByAlias(owner, out ShardDescriptor? shard))
        {
            return SearchOutcome.Error(StatusCodes.Status404NotFound, "not-found", "The shard was not found.");
        }

        if (shard.WriteAuth is null)
        {
            http.Response.Headers.Allow = "GET";
            return SearchOutcome.NotSupported(StatusCodes.Status405MethodNotAllowed, $"Shard '{shard.Alias.Value}' does not accept writes.");
        }

        // "." and ".." are lexically valid ids but name no resource, and a transport may normalise them to another endpoint.
        // A reserved id names a gateway control identity (a sentinel or lineage marker) and is never client-addressable;
        // it gets the same answer, so the refusal reveals nothing about the namespace.
        if (id is not null
            && (id is "." or ".." || !ResourceId.TryParse(id, out ResourceId? parsed) || ReservedIdNamespace.IsReserved(parsed)))
        {
            return SearchOutcome.Invalid("The resource id is not valid.");
        }

        switch (IdempotencyKey.Read(http.Request.Headers[IdempotencyKey.HeaderName], out _))
        {
            case IdempotencyKey.Problem.Missing:
                return SearchOutcome.Error(StatusCodes.Status400BadRequest, "required", "Every write must carry an Idempotency-Key header.");
            case IdempotencyKey.Problem.Invalid:
                return SearchOutcome.Invalid("The Idempotency-Key header must be one structured-field string of 1 to 255 printable characters.");
        }

        if (http.Request.QueryString.HasValue || ConditionalHeaders.Any(http.Request.Headers.ContainsKey))
        {
            return SearchOutcome.NotSupported(StatusCodes.Status400BadRequest, "Conditional writes and write parameters are not supported.");
        }

        return HttpMethods.IsDelete(http.Request.Method)
            ? SearchOutcome.Unavailable(LedgerNotConfigured)
            : await AdmitBodyAsync(http, type, id, request.Budget.Token);
    }

    internal static async Task<IResult> AdmitBodyAsync(HttpContext http, ResourceType type, string? id, CancellationToken cancellationToken)
    {
        if (!IsFhirJson(http.Request.ContentType))
        {
            return SearchOutcome.NotSupported(StatusCodes.Status415UnsupportedMediaType, "A write body must be application/fhir+json in UTF-8.");
        }

        long? declared = http.Request.ContentLength;
        (byte[] Buffer, int Length)? read = declared > MaxBodyBytes ? null : await ReadBodyAsync(http.Request.Body, declared, cancellationToken);
        if (read is not { } body)
        {
            return SearchOutcome.Error(StatusCodes.Status413PayloadTooLarge, "too-long", "The write body is larger than this host accepts.");
        }

        // Admission owns the only copy of the body's bytes (ReadBodyAsync hands over its working buffer) and clears it on
        // every outcome, because a body may hold PHI.
        try
        {
            return IsResource(body.Buffer.AsMemory(0, body.Length), type, id)
                ? SearchOutcome.Unavailable(LedgerNotConfigured)
                : SearchOutcome.Invalid(id is null
                    ? $"The body must be a {type.Value} resource."
                    : $"The body must be a {type.Value} resource whose id is the id in the URL.");
        }
        finally
        {
            Array.Clear(body.Buffer);
        }
    }

    /// <summary>
    /// True when the body is one valid UTF-8 JSON object with exactly one <c>resourceType</c>, the route type, and, on
    /// <c>PUT</c>, exactly one <c>id</c>, the route id. A repeated member is refused because the backend that later
    /// receives these bytes might read the other value. On <c>POST</c> the gateway assigns the id before placement and
    /// ignores any body id (write placement, HTTP contract), so a body id is not checked here.
    /// </summary>
    /// <remarks>
    /// The whole buffer is checked as UTF-8 first, as <c>Searchset.Read</c> does: <see cref="JsonDocument"/> defers that
    /// check inside strings, so an invalid byte in a value this path never decodes would otherwise pass. Every string the
    /// path decodes (every top-level member name, and the <c>resourceType</c> and <c>id</c> values) must also be valid
    /// UTF-16; an escaped lone surrogate cannot be decoded, which <see cref="JsonProperty.Name"/> and
    /// <see cref="JsonElement.GetString"/> report as <see cref="InvalidOperationException"/>. The value kind is checked
    /// before each value is read, so that exception has no other cause here.
    /// <para>
    /// Strings this path does not read, such as nested values, are not validated: an escaped lone surrogate there passes
    /// admission. That is safe only because nothing decodes or reserializes the body and no write is dispatched (A1). Any
    /// later code that decodes, rewrites or reserializes nested content, including dispatch (A3), must revalidate it first.
    /// </para>
    /// </remarks>
    private static bool IsResource(ReadOnlyMemory<byte> body, ResourceType type, string? id)
    {
        if (!Utf8.IsValid(body.Span))
        {
            return false;
        }

        try
        {
            // Parsed in place over the caller's buffer: a document over ReadOnlyMemory makes no copy of the body.
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            int types = 0, ids = 0;
            bool typeMatches = false, idMatches = false;
            foreach (JsonProperty member in document.RootElement.EnumerateObject())
            {
                // Decode every member name, not only those that might match, so an undecodable one is always refused.
                switch (member.Name)
                {
                    case "resourceType":
                        types++;
                        typeMatches = member.Value.ValueKind == JsonValueKind.String
                            && string.Equals(member.Value.GetString(), type.Value, StringComparison.Ordinal);
                        break;
                    case "id":
                        ids++;
                        idMatches = member.Value.ValueKind == JsonValueKind.String
                            && string.Equals(member.Value.GetString(), id, StringComparison.Ordinal);
                        break;
                }
            }

            return types == 1 && typeMatches && (id is null ? ids <= 1 : ids == 1 && idMatches);
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // An escaped lone surrogate in a decoded member name, resourceType or id.
            return false;
        }
    }

    // No parameter, or exactly one: charset=utf-8, compared after RFC 9110 quoted-string unescaping (section 5.6.4), so
    // charset="utf-8" and charset=utf-8 are the same; GetUnescapedValue removes the quotes and backslash escapes. A repeated
    // charset is refused even when both agree: a parameter name must not occur more than once.
    private static bool IsFhirJson(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? media)
        && media.MediaType.Equals(JsonMediaType, StringComparison.OrdinalIgnoreCase)
        && media.Parameters.Count switch
        {
            0 => true,
            1 => media.Parameters[0].Name.Equals("charset", StringComparison.OrdinalIgnoreCase)
                && media.Parameters[0].GetUnescapedValue().Equals("utf-8", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

    /// <summary>
    /// Reads at most one byte past the limit, so an unannounced oversized body is refused without buffering it. The buffer
    /// starts at the declared length plus one byte (to see the end in the same read) or, when the length is unknown, at
    /// <see cref="InitialBodyBytes"/>, and doubles only as the body arrives, so a small or slow body never holds the whole
    /// limit. Because a body may hold PHI, every buffer the read outgrows is cleared, and so is the last one unless it is
    /// handed back: on a refusal, an exception or cancellation nothing of the body remains.
    /// </summary>
    /// <param name="body">The request body.</param>
    /// <param name="declaredLength">The declared <c>Content-Length</c>, or <see langword="null"/> when it is unknown.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// The working buffer itself and the body's length in it, not a copy: the caller owns the only plaintext and must clear
    /// the buffer. <see langword="null"/> when the body exceeds the limit.
    /// </returns>
    internal static async Task<(byte[] Buffer, int Length)?> ReadBodyAsync(Stream body, long? declaredLength, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[declaredLength is >= 0 and <= MaxBodyBytes ? (int)declaredLength.Value + 1 : InitialBodyBytes];
        int total = 0;
        bool handedOver = false;
        try
        {
            while (true)
            {
                if (total == buffer.Length)
                {
                    if (total > MaxBodyBytes)
                    {
                        return null;
                    }

                    byte[] larger = new byte[Math.Min(Math.Max(buffer.Length * 2, InitialBodyBytes), MaxBodyBytes + 1)];
                    buffer.CopyTo(larger, 0);
                    Array.Clear(buffer);
                    buffer = larger;
                }

                int read = await body.ReadAsync(buffer.AsMemory(total), cancellationToken);
                if (read == 0)
                {
                    handedOver = true;
                    return (buffer, total);
                }

                total += read;
            }
        }
        finally
        {
            if (!handedOver)
            {
                Array.Clear(buffer);
            }
        }
    }
}
