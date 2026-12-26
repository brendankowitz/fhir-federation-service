using Microsoft.Extensions.Configuration;

namespace Ignixa.Federation.Tests.Integration.Writes;

/// <summary>
/// An in-memory configuration source whose settings a test can replace after the host builder has read them, as a reload
/// would, so a value captured while the host is built and one captured later can be made to differ.
/// </summary>
internal sealed class ReloadableSettings : IConfigurationSource
{
    private readonly ReloadableProvider _provider;

    public ReloadableSettings(IEnumerable<KeyValuePair<string, string?>> settings) => _provider = new ReloadableProvider(settings);

    public IConfigurationProvider Build(IConfigurationBuilder builder) => _provider;

    /// <summary>Replaces every setting and signals a reload.</summary>
    public void Replace(IEnumerable<KeyValuePair<string, string?>> settings) => _provider.Replace(settings);

    private sealed class ReloadableProvider(IEnumerable<KeyValuePair<string, string?>> initial) : ConfigurationProvider
    {
        private Dictionary<string, string?> _current = new(initial, StringComparer.OrdinalIgnoreCase);

        public override void Load() => Data = new Dictionary<string, string?>(_current, StringComparer.OrdinalIgnoreCase);

        public void Replace(IEnumerable<KeyValuePair<string, string?>> settings)
        {
            _current = new Dictionary<string, string?>(settings, StringComparer.OrdinalIgnoreCase);
            Load();
            OnReload();
        }
    }
}
