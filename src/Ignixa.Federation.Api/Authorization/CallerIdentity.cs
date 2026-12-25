using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Ignixa.Federation.Api.Continuations;

namespace Ignixa.Federation.Api.Authorization;

/// <summary>
/// The one reading of an authenticated caller's identity claims (design spec §7.4, §10.4), shared by continuation binding
/// and caller admission so that they cannot accept different callers.
/// </summary>
/// <remarks>
/// <para>
/// A caller is identified only when its token carries exactly one non-blank <c>sub</c>; at most one <c>oid</c>, which is
/// non-blank when present; and every supplied client-identifier form (<c>client_id</c>, <c>azp</c>, <c>appid</c>) at most
/// once and all agreeing, with well-formed text throughout. Claim names are matched ordinally against the raw claim types
/// (inbound claim mapping is off), so an <c>OID</c> or <c>Roles</c> claim is not the <c>oid</c> or a role. Anything else (a
/// duplicate or empty <c>oid</c>, a missing or duplicate <c>sub</c>, disagreeing client identifiers, ill-formed text)
/// identifies no one, and the caller is refused.
/// </para>
/// <para>
/// A continuation additionally binds an <c>oid</c> or, without one, a client identifier (§7.4). A caller with neither is
/// identified, so it may read, but has no <see cref="Binding"/>, so it may not search: that is the v1 behaviour of both.
/// </para>
/// <para>No identifier is rendered by <see cref="object.ToString"/>.</para>
/// </remarks>
internal sealed class CallerIdentity
{
    private static readonly string[] ClientIdClaims = ["client_id", "azp", "appid"];

    private CallerIdentity(ContinuationBinding? binding, string principalKey)
    {
        Binding = binding;
        PrincipalKey = principalKey;
    }

    /// <summary>
    /// Gets the continuation binding: issuer, subject, object id (or client id) and roles; <see langword="null"/> when the
    /// caller has neither an object id nor a client id, which a search refuses.
    /// </summary>
    public ContinuationBinding? Binding { get; }

    /// <summary>
    /// Gets the caller-admission key: a digest of the issuer and the <c>oid</c>, or the <c>sub</c> when there is no
    /// <c>oid</c>. Roles and client identifiers are not part of it, so changing them never widens a budget.
    /// </summary>
    public string PrincipalKey { get; }

    /// <summary>Reads the caller from an authenticated identity whose token was validated against <paramref name="issuer"/>.</summary>
    /// <param name="issuer">The pinned issuer the token was validated against.</param>
    /// <param name="identity">The authenticated identity.</param>
    /// <returns>The caller, or <see langword="null"/> when the claims identify no one.</returns>
    public static CallerIdentity? Read(string issuer, ClaimsIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!TrySingle(identity, "sub", out string? subject) || subject is null
            || !TrySingle(identity, "oid", out string? objectId)
            || !TryClientId(identity, out string? clientId))
        {
            return null;
        }

        ContinuationBinding? binding = null;
        byte[] material;
        try
        {
            // A blank oid is malformed, not absent; the key's text must be well formed, as the binding's is.
            if (string.IsNullOrWhiteSpace(subject) || (objectId is not null && string.IsNullOrWhiteSpace(objectId)))
            {
                return null;
            }

            string principal = objectId is not null ? "oid:" + objectId : "sub:" + subject;
            material = StrictUtf8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{issuer.Length}:{issuer}|{principal}"), nameof(identity));
            if (objectId is not null || clientId is not null)
            {
                // The oid, when present, takes precedence over the client identifier.
                binding = ContinuationBinding.Create(issuer, subject, objectId, clientId, Named(identity, "roles").Select(c => c.Value));
            }
        }
        catch (ArgumentException)
        {
            return null;
        }

        return new CallerIdentity(binding, Convert.ToHexString(SHA256.HashData(material)));
    }

    private static bool TrySingle(ClaimsIdentity identity, string type, out string? value)
    {
        value = null;
        foreach (Claim claim in Named(identity, type))
        {
            if (value is not null)
            {
                return false;
            }

            value = claim.Value;
        }

        return true;
    }

    private static IEnumerable<Claim> Named(ClaimsIdentity identity, string type) =>
        identity.Claims.Where(c => string.Equals(c.Type, type, StringComparison.Ordinal));

    // Every supplied form must agree, so no form silently overrides another; a disagreement fails even when an oid would
    // take precedence in the binding.
    private static bool TryClientId(ClaimsIdentity identity, out string? clientId)
    {
        clientId = null;
        foreach (string type in ClientIdClaims)
        {
            if (!TrySingle(identity, type, out string? value))
            {
                return false;
            }

            if (value is null)
            {
                continue;
            }

            if (clientId is not null && !string.Equals(clientId, value, StringComparison.Ordinal))
            {
                return false;
            }

            clientId = value;
        }

        return true;
    }
}
