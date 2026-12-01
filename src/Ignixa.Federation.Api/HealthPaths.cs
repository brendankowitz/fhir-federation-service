namespace Ignixa.Federation.Api;

/// <summary>
/// The probe paths of the health checks. The host maps them, and the refusals leave everything at or under them alone,
/// because the health routes match case-insensitively and a spelling such as <c>/Health/live</c> is also a valid type and id.
/// </summary>
internal static class HealthPaths
{
    /// <summary>The liveness probe.</summary>
    public const string Live = "/health/live";

    /// <summary>The readiness probe.</summary>
    public const string Ready = "/health/ready";
}
