using Microsoft.Extensions.Configuration;

namespace Ignixa.Federation.Shards.Configuration;

/// <summary>
/// An immutable capture of configuration settings, taken once, that consumers read instead of the live configuration, so a
/// later change or reload cannot reach them. It holds credential settings, so no text it produces carries a value:
/// <see cref="ToString"/> reports only the count of settings, and it never logs or throws with one.
/// </summary>
/// <remarks>Thread-safe: immutable after construction.</remarks>
internal sealed class ConfigurationCapture
{
    private readonly IConfigurationRoot _configuration;

    /// <summary>Initializes a new instance of the <see cref="ConfigurationCapture"/> class.</summary>
    /// <param name="settings">The captured settings, keyed by full path, including explicit <see langword="null"/> leaves. Copied.</param>
    public ConfigurationCapture(IEnumerable<KeyValuePair<string, string?>> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Settings = [.. settings];
        _configuration = new ConfigurationBuilder().Add(new Source(Settings)).Build();
    }

    /// <summary>Gets the captured settings, keyed by full path.</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> Settings { get; }

    /// <summary>Gets a read-only section of the capture.</summary>
    /// <param name="path">The section's full path.</param>
    /// <returns>The section; setting a value through it throws.</returns>
    public IConfigurationSection GetSection(string path) => _configuration.GetSection(path);

    /// <summary>Gets the capture as read-only configuration.</summary>
    public IConfiguration Configuration => _configuration;

    /// <inheritdoc />
    public override string ToString() => $"{nameof(ConfigurationCapture)} ({Settings.Count} settings)";

    private sealed class Source(IReadOnlyList<KeyValuePair<string, string?>> settings) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new Provider(settings);
    }

    private sealed class Provider : ConfigurationProvider
    {
        public Provider(IReadOnlyList<KeyValuePair<string, string?>> settings)
        {
            foreach ((string key, string? value) in settings)
            {
                Data[key] = value;
            }
        }

        public override void Set(string key, string? value) => throw new NotSupportedException("A configuration capture is read-only.");
    }
}
