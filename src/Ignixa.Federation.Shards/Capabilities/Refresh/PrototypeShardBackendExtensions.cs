using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Configuration;
using Ignixa.Federation.Shards.Credentials;
using Ignixa.Federation.Shards.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// Composes the prototype shard backend from bound <see cref="FederationOptions"/>: the prototype backend catalog, Azure
/// shard credentials, and the existing shared router and capability refresh.
/// </summary>
public static class PrototypeShardBackendExtensions
{
    /// <summary>
    /// Validates the federation settings, the per-shard wire ceilings and the secret mount inputs, and only then registers
    /// the shared shard backend through <see cref="ShardCapabilityRefreshExtensions.AddShardBackend(IServiceCollection, ShardRegistry, IShardCredentialProvider, TimeSpan, long, IReadOnlyDictionary{ShardId, ShardRequestLimits})"/>.
    /// </summary>
    /// <param name="services">The host service collection.</param>
    /// <param name="options">The bound federation options. The shard registry, call deadline and response limit are captured at registration.</param>
    /// <param name="wireLimits">
    /// Exactly one search ceiling per configured shard, matched by <see cref="ShardId"/> equality whatever comparer the
    /// dictionary uses. The mapping is copied.
    /// </param>
    /// <param name="secretMountRoot">
    /// The fully qualified local directory of the operator-provisioned secret mount. Required, and only inspected, when a
    /// shard uses client credentials; managed-identity-only configurations never look at it.
    /// </param>
    /// <param name="secretFiles">
    /// The logical secret name to leaf file name map, compared ordinally. Required, and only inspected, when a shard uses
    /// client credentials. Every client-credentials <c>SecretName</c> must be a key.
    /// </param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    /// <remarks>
    /// <para>Nothing is registered unless every check passes. Registration reads no secret file, requests no token and sends
    /// nothing; a client-credentials secret is read only when a backend call needs it, and fails closed. The backend call
    /// deadline must be positive, no longer than the transport can enforce (<c>uint.MaxValue - 1</c> milliseconds) and no
    /// longer than <c>Timeouts.Request</c>; <c>Limits.MaxResponseBytes</c> must be positive and at most
    /// <see cref="Array.MaxLength"/>. Tenant and client identifiers are checked syntactically, without creating an SDK
    /// credential or verifying identity existence, permissions or token issuance.</para>
    /// <para>It also registers one <see cref="IReadOnlyDictionary{TKey, TValue}"/> from <see cref="ShardId"/> to
    /// <see cref="Core.Execution.Counts.CountDialect"/> covering every shard, chosen by its pinned profile. The map certifies
    /// no count: a host still refuses every count-only search and requested total, because the catalog proves no exact-count
    /// shape. It exists for the distributed reverse chain, which measures count requests; the stock catalog certifies no
    /// distributed reverse chain, so admission does not verify the dialects and nothing on the stock host sends a count
    /// through them.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="services"/>, <paramref name="options"/> or <paramref name="wireLimits"/> is <see langword="null"/>.</exception>
    /// <exception cref="OptionsValidationException">
    /// Any input is invalid. Each failure starts with its configuration path (an index, never a submitted value) and no
    /// submitted value or secret is echoed. There is no inner exception.
    /// </exception>
    /// <exception cref="InvalidOperationException">A registry, router or refresher is already registered; nothing is changed.</exception>
    public static IServiceCollection AddPrototypeShardBackend(
        this IServiceCollection services,
        FederationOptions options,
        IReadOnlyDictionary<ShardId, ShardRequestLimits> wireLimits,
        string? secretMountRoot = null,
        IEnumerable<KeyValuePair<string, string>>? secretFiles = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(wireLimits);

        var failures = new List<string>();
        TimeSpan backendCall = options.Timeouts.BackendCall;
        long maxResponseBytes = options.Limits.MaxResponseBytes;
        CheckTransport(backendCall, options.Timeouts.Request, maxResponseBytes, failures);

        _ = ShardRegistry.TryCreate(options.Shards, PrototypeBackendCatalog.Profiles, out ShardRegistry? registry, out IReadOnlyList<string> registryErrors);
        failures.AddRange(registryErrors);

        Dictionary<ShardId, ShardRequestLimits> limits = CopyLimits(wireLimits, failures);
        MountedShardSecretResolver? mounted = null;
        if (registry is not null)
        {
            CheckLimitsCoverShards(registry, limits, failures);
            if (registry.Shards.Any(shard => shard.Auth is ClientCredentialsAuth))
            {
                mounted = BuildMount(secretMountRoot, secretFiles, failures);
            }

            foreach (ShardDescriptor shard in registry.Shards)
            {
                CheckAuth(shard, mounted, failures);
            }
        }

        if (registry is null || failures.Count > 0)
        {
            throw new OptionsValidationException(nameof(FederationOptions), typeof(FederationOptions), failures);
        }

        IShardSecretResolver secrets = mounted is null ? NoSecrets.Instance : mounted;
        services.AddShardBackend(registry, new AzureShardCredentialProvider(secrets), backendCall, maxResponseBytes, limits);
        return services.AddSingleton(PrototypeBackendCatalog.CountDialects(registry.Shards));
    }

    /// <summary>
    /// Registers the prototype shard backend from a federation configuration section by reading it explicitly
    /// (no reflection binding) and composing it through the options-based overload.
    /// </summary>
    /// <param name="services">The service collection to register into.</param>
    /// <param name="federationSection">
    /// The federation section: <c>Shards</c> (with per-shard <c>WireLimits</c>), <c>Timeouts</c>, <c>Limits</c> and
    /// <c>Backend:SecretMountRoot</c> / <c>Backend:SecretFiles</c>. The backend mount settings are read only when a
    /// shard uses <c>ClientCredentials</c>; a managed-identity-only configuration never reads them.
    /// </param>
    /// <returns>The same collection, for chaining.</returns>
    /// <exception cref="OptionsValidationException">
    /// A setting is malformed, has the wrong shape, or fails the composition's validation. Failures name the
    /// configuration path of the offending setting and never echo submitted values. Nothing is registered.
    /// </exception>
    /// <exception cref="InvalidOperationException">A backend is already registered.</exception>
    /// <remarks>
    /// Secret values are not read here; credential resolution stays deferred to the first call. Numeric collection keys
    /// are treated as indexes, so gaps in a configured list are tolerated and failures name the configured key.
    /// Omit <c>LinkBaseAliases</c> or use an empty JSON array when a shard has no additional bases. A section reads the
    /// merged values of every configuration source, so a credential cleared by a higher-priority source can still be
    /// inherited from a lower one; register from the root
    /// (<see cref="AddPrototypeShardBackend(IServiceCollection, IConfigurationRoot)"/>) to refuse that.
    /// Omit <c>Timeouts:BackendCall</c>, <c>Timeouts:Request</c> or <c>Limits:MaxResponseBytes</c> to use its default;
    /// an explicit null is refused. The call deadline and response limit the transport was built with are registered as
    /// a <see cref="ShardTransportCapture"/>, so a host that reads the same settings again later can tell whether they
    /// changed in between.
    /// </remarks>
    public static IServiceCollection AddPrototypeShardBackend(this IServiceCollection services, IConfigurationSection federationSection)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(federationSection);

        return services.AddPrototypeShardBackend(federationSection, layers: null);
    }

    /// <summary>
    /// Registers the prototype shard backend from the <c>Federation</c> section of a configuration root, as
    /// <see cref="AddPrototypeShardBackend(IServiceCollection, IConfigurationSection)"/> does, and applies the layering rule
    /// to each shard's <c>Auth</c> (<see cref="ConfigurationLayers"/>): a credential that a higher-priority source clears
    /// (<c>null</c>, <c>""</c> or <c>[]</c>, with no settings of its own) is refused rather than inherited from a lower one.
    /// Prefer this overload: a section alone cannot tell which source set a key.
    /// </summary>
    /// <param name="services">The service collection to register into.</param>
    /// <param name="configuration">The configuration root holding the <c>Federation</c> section.</param>
    /// <returns>The same collection, for chaining.</returns>
    /// <exception cref="OptionsValidationException">As for the section overload, and for a cleared <c>Auth</c>. Nothing is registered.</exception>
    /// <exception cref="InvalidOperationException">A backend is already registered.</exception>
    public static IServiceCollection AddPrototypeShardBackend(this IServiceCollection services, IConfigurationRoot configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        return services.AddPrototypeShardBackend(configuration.GetSection(FederationOptions.SectionName), configuration);
    }

    private static IServiceCollection AddPrototypeShardBackend(this IServiceCollection services, IConfigurationSection federationSection, IConfiguration? layers)
    {
        PrototypeShardBackendSettings settings = PrototypeShardBackendSettings.Read(federationSection, layers);
        try
        {
            services.AddPrototypeShardBackend(settings.Options, settings.WireLimits, settings.SecretMountRoot, settings.SecretFiles);
            return services.AddSingleton(new ShardTransportCapture(settings.Options.Timeouts.BackendCall, settings.Options.Limits.MaxResponseBytes));
        }
        catch (OptionsValidationException ex)
        {
            throw settings.Translate(ex);
        }
    }

    private static void CheckTransport(TimeSpan backendCall, TimeSpan request, long maxResponseBytes, List<string> failures)
    {
        const string callPath = "Federation:Timeouts:BackendCall";
        if (backendCall <= TimeSpan.Zero || backendCall > HttpShardClient.MaxCallTimeout)
        {
            failures.Add($"{callPath}: must be positive and no longer than the transport deadline limit.");
        }

        if (backendCall > request)
        {
            failures.Add($"{callPath}: must not exceed Federation:Timeouts:Request.");
        }

        if (maxResponseBytes <= 0 || maxResponseBytes > Array.MaxLength)
        {
            failures.Add("Federation:Limits:MaxResponseBytes: must be positive and no larger than the largest supported array.");
        }
    }

    // Copied under default ShardId equality, so a caller's comparer can neither hide a repeat nor change which shard matches.
    private static Dictionary<ShardId, ShardRequestLimits> CopyLimits(
        IReadOnlyDictionary<ShardId, ShardRequestLimits> wireLimits,
        List<string> failures)
    {
        var copy = new Dictionary<ShardId, ShardRequestLimits>();
        foreach ((ShardId? key, ShardRequestLimits? value) in wireLimits)
        {
            if (key is null || value is null)
            {
                failures.Add("wireLimits: every entry needs a shard id and limits.");
            }
            else if (!copy.TryAdd(key, value))
            {
                failures.Add("wireLimits: a shard may appear only once.");
            }
        }

        return copy;
    }

    private static void CheckLimitsCoverShards(
        ShardRegistry registry,
        Dictionary<ShardId, ShardRequestLimits> limits,
        List<string> failures)
    {
        foreach (ShardDescriptor shard in registry.Shards)
        {
            if (!limits.ContainsKey(shard.Id))
            {
                failures.Add($"Federation:Shards:{shard.Ordinal}:WireLimits: is required.");
            }
        }

        if (limits.Keys.Any(key => !registry.TryGetById(key, out _)))
        {
            failures.Add("wireLimits: an entry matches no configured shard.");
        }
    }

    // Construction does no I/O; the constructor's ParamName says whether the root or a leaf was refused.
    private static MountedShardSecretResolver? BuildMount(
        string? root,
        IEnumerable<KeyValuePair<string, string>>? files,
        List<string> failures)
    {
        if (root is null)
        {
            failures.Add("secretMountRoot: is required for client credentials.");
        }

        if (files is null)
        {
            failures.Add("secretFiles: is required for client credentials.");
        }

        if (root is null || files is null)
        {
            return null;
        }

        try
        {
            return new MountedShardSecretResolver(root, files);
        }
        catch (ArgumentException ex)
        {
            failures.Add(ex.ParamName == "rootDirectory"
                ? "secretMountRoot: must be a fully qualified local directory path."
                : "secretFiles: every entry needs a non-blank, unique name and a plain, safe file name.");
            return null;
        }
    }

    private static void CheckAuth(ShardDescriptor shard, MountedShardSecretResolver? mounted, List<string> failures)
    {
        string path = $"Federation:Shards:{shard.Ordinal}:Auth";
        switch (shard.Auth)
        {
            case ManagedIdentityAuth managed:
                CheckResource(managed.Resource, path, failures);
                CheckClientId(managed.ClientId, path, failures);
                break;
            case ClientCredentialsAuth client:
                CheckResource(client.Resource, path, failures);
                CheckClientId(client.ClientId, path, failures);
                // The tenant goes into an authority path segment. A UUID or a DNS-like name is safe there.
                if (!char.IsAsciiLetterOrDigit(client.TenantId[0]) ||
                    !char.IsAsciiLetterOrDigit(client.TenantId[^1]) ||
                    client.TenantId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
                {
                    failures.Add($"{path}:TenantId: must be an alphanumeric identifier or domain name.");
                }

                if (mounted is not null && !mounted.Maps(client.SecretName))
                {
                    failures.Add($"{path}:SecretName: is not mapped by secretFiles.");
                }

                break;
        }
    }

    private static void CheckClientId(string? clientId, string path, List<string> failures)
    {
        if (clientId is not null && clientId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            failures.Add($"{path}:ClientId: must not contain white space or control characters.");
        }
    }

    private static void CheckResource(string resource, string path, List<string> failures)
    {
        if (!AzureShardCredentialProvider.IsValidResource(resource))
        {
            failures.Add($"{path}:Resource: must not contain white space or control characters or end in /.default.");
        }
    }

    // Managed-identity-only hosts supply no mount; any secret request is still refused rather than invented.
    private sealed class NoSecrets : IShardSecretResolver
    {
        public static readonly NoSecrets Instance = new();

        public ValueTask<string> ResolveAsync(string secretName, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ShardCredentialException(ShardCredentialFailure.SecretUnavailable);
        }
    }
}
