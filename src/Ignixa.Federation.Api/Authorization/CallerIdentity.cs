using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Ignixa.Federation.Api.Continuations;

namespace Ignixa.Federation.Api.Authorization;

/// <summary>
/// The readings of an authenticated caller's identity claims (design spec §7.4, §10.4). Caller admission and continuation
/// binding derive their principal from the one <see cref="ReadPrincipalKey"/>, so they cannot key the same caller apart.
/// </summary>
/// <remarks>
/// <para>
/// <b>Admission key</b> (every search and read): the pinned issuer and exactly one non-blank <c>oid</c>, or, when the token
/// carries no <c>oid</c>, exactly one non-blank <c>sub</c>. Roles and client identifiers are not read. A repeated or blank
/// <c>oid</c>, or no <c>oid</c> and no single usable <c>sub</c>, identifies no principal.
/// </para>
/// <para>
/// <b>Search binding</b> (search and continuation, unchanged from v1): additionally exactly one non-blank <c>sub</c>; every
/// supplied client-identifier form (<c>client_id</c>, <c>azp</c>, <c>appid</c>) at most once and all agreeing; and, without an
/// <c>oid</c>, a client identifier. Claim names are matched ordinally against the raw claim types (inbound claim mapping is
/// off), so an <c>OID</c> or <c>Roles</c> claim is not the <c>oid</c> or a role. No identifier is rendered by
/// <see cref="object.ToString"/>.
/// </para>
/// </remarks>
internal sealed class CallerIdentity
{
    private static readonly string[] ClientIdClaims = ["client_id", "azp", "appid"];

    private CallerIdentity(ContinuationBinding binding, string principalKey)
    {
        Binding = binding;
        PrincipalKey = principalKey;
    }

    /// <summary>Gets the continuation binding: issuer, subject, object id (or client id) and roles.</summary>
    public ContinuationBinding Binding { get; }

    /// <summary>Gets the caller-admission key (see <see cref="ReadPrincipalKey"/>).</summary>
    public string PrincipalKey { get; }

    /// <summary>
    /// Reads the caller-admission key: a SHA-256 digest of the issuer and the single non-blank <c>oid</c>, or of the single
    /// non-blank <c>sub</c> when there is no <c>oid</c>.
    /// </summary>
    /// <param name="issuer">The pinned issuer the token was validated against.</param>
    /// <param name="identity">The authenticated identity.</param>
    /// <returns>The key, or <see langword="null"/> when the claims identify no principal.</returns>
    public static string? ReadPrincipalKey(string issuer, ClaimsIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!TrySingle(identity, "oid", out string? objectId))
        {
            return null;
        }

        string? principal = objectId is not null
            ? string.IsNullOrWhiteSpace(objectId) ? null : "oid:" + objectId
            : TrySingle(identity, "sub", out string? subject) && !string.IsNullOrWhiteSpace(subject) ? "sub:" + subject : null;
        if (principal is null)
        {
            return null;
        }

        try
        {
            byte[] material = StrictUtf8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{issuer.Length}:{issuer}|{principal}"), nameof(identity));
            return Convert.ToHexString(SHA256.HashData(material));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Reads a searching caller: its continuation binding and its admission key.</summary>
    /// <param name="issuer">The pinned issuer the token was validated against.</param>
    /// <param name="identity">The authenticated identity.</param>
    /// <returns>The caller, or <see langword="null"/> when the claims do not support a continuation binding.</returns>
    public static CallerIdentity? Read(string issuer, ClaimsIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!TrySingle(identity, "sub", out string? subject) || subject is null
            || !TrySingle(identity, "oid", out string? objectId)
            || !TryClientId(identity, out string? clientId))
        {
            return null;
        }

        ContinuationBinding binding;
        try
        {
            // The oid, when present, takes precedence over the client identifier.
            binding = ContinuationBinding.Create(issuer, subject, objectId, clientId, Named(identity, "roles").Select(c => c.Value));
        }
        catch (ArgumentException)
        {
            return null;
        }

        // The binding has refused a blank sub or oid, so the admission key exists.
        return ReadPrincipalKey(issuer, identity) is { } key ? new CallerIdentity(binding, key) : null;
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
