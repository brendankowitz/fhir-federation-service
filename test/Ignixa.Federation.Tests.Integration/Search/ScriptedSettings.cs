using Microsoft.Extensions.Configuration;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// An in-memory configuration source that runs a test's hook on every value read, so a test can change a setting (with or
/// without signalling a reload) at the moment another setting is read, or make one setting churn or throw.
/// </summary>
internal sealed class ScriptedSettings : ConfigurationProvider, IConfigurationSource
{
    public ScriptedSettings(IEnumerable<KeyValuePair<string, string?>> settings) =>
        Data = new Dictionary<string, string?>(settings, StringComparer.OrdinalIgnoreCase);

    /// <summary>Runs before each value read with the key read; it may call <see cref="Set"/> or throw.</summary>
    public Action<string>? OnRead { get; set; }

    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    public override bool TryGet(string key, out string? value)
    {
        OnRead?.Invoke(key);
        return base.TryGet(key, out value);
    }

    /// <summary>Sets one value, and signals a reload when asked.</summary>
    public void Set(string key, string? value, bool signal)
    {
        Data[key] = value;
        if (signal)
        {
            OnReload();
        }
    }
}
