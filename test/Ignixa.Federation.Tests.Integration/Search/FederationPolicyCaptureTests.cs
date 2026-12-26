using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Shards.UnitTests.Capabilities;
using Ignixa.Federation.Tests.Integration.Writes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The policy copy is one generation of the <c>Federation</c> settings, including the section's own value, and nothing in
/// the capture reads live configuration after it. A provider can swap its data in the middle of the walk (before it
/// signals the reload), so the copy is accepted only when two consecutive full reads agree; a configuration that keeps
/// changing fails startup.
/// </summary>
public sealed class FederationPolicyCaptureTests
{
    private const string Unsettled = "Federation: the settings changed while they were being read and did not settle after 3 attempts.";

    // Three sibling sections: whatever order the walk takes, the middle one is read after one and before another.
    private static readonly Dictionary<string, string?> First = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Federation:Alpha:Value"] = "a1",
        ["Federation:Middle:Value"] = "m1",
        ["Federation:Omega:Value"] = "o1",
    };

    private static readonly Dictionary<string, string?> Second = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Federation:Alpha:Value"] = "a2",
        ["Federation:Middle:Value"] = "m2",
        ["Federation:Omega:Value"] = "o2",
    };

    private const string Request = "Federation:Timeouts:Request";

    private const string MaxResponseBytes = "Federation:Limits:MaxResponseBytes";

    private static readonly Dictionary<string, string?> Slow = new(StringComparer.OrdinalIgnoreCase)
    {
        [Request] = "00:01:00",
        [MaxResponseBytes] = "1048576",
    };

    private static readonly Dictionary<string, string?> Large = new(StringComparer.OrdinalIgnoreCase)
    {
        [Request] = "00:00:30",
        [MaxResponseBytes] = "104857600",
    };

    /// <summary>A single change under the walk settles on the new generation, whether or not the provider raises a reload.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangeDuringTheWalk_SettlesOnTheNewGeneration_NeverAMixture(bool raiseReload)
    {
        var provider = new ShiftingSettings([First, Second], trigger: "Federation:Middle:Value", once: true, raiseReload: raiseReload);

        FederationPolicy policy = Capture(provider);

        provider.Shifts.ShouldBe(1, "the walk crossed the change");
        policy.Settings.OrderBy(s => s.Key, StringComparer.Ordinal).ShouldBe(
            [KeyValuePair.Create("Alpha:Value", (string?)"a2"), KeyValuePair.Create("Middle:Value", (string?)"m2"), KeyValuePair.Create("Omega:Value", (string?)"o2")]);
    }

    /// <summary>
    /// Reloads that alternate two generations field by field can make two whole walks equal while each holds a combination
    /// that never existed (here a 60 s request deadline with a 100 MiB response limit). The provider raises its reload
    /// token as <see cref="ConfigurationProvider"/> does on a reload, so the capture never takes that combination: it
    /// settles on one real generation or fails.
    /// </summary>
    [Fact]
    public void FieldByFieldReloads_NeverCaptureACombinationThatNeverExisted()
    {
        var provider = new AlternatingSettings([Slow, Large], [Request, MaxResponseBytes]);

        FederationPolicy policy = Capture(provider);

        provider.Reloads.ShouldBeGreaterThan(0);
        Dictionary<string, string?> captured = policy.Settings.ToDictionary(s => $"Federation:{s.Key}", s => s.Value, StringComparer.OrdinalIgnoreCase);
        bool real = Same(captured, Slow) || Same(captured, Large);
        (real || policy.Failures.SequenceEqual([Unsettled])).ShouldBeTrue(
            $"the capture must be one real generation or fail; it took Request={captured.GetValueOrDefault(Request)}, MaxResponseBytes={captured.GetValueOrDefault(MaxResponseBytes)}");

        static bool Same(Dictionary<string, string?> captured, Dictionary<string, string?> generation) =>
            captured.Count == generation.Count && generation.All(g => captured.TryGetValue(g.Key, out string? value) && value == g.Value);
    }

    [Fact]
    public void ASettingsTreeThatNeverSettles_FailsTheCapture()
    {
        var provider = new ShiftingSettings([First, Second], trigger: "Federation:Middle:Value", once: false);

        FederationPolicy policy = Capture(provider);

        policy.Failures.ShouldBe([Unsettled]);
        policy.Writes.Enabled.ShouldBeFalse();
    }

    /// <summary>The section's own value is part of the copy: a change only to it is a change.</summary>
    [Fact]
    public void ASectionValueThatNeverSettles_FailsTheCapture()
    {
        var withValue = new Dictionary<string, string?>(First, StringComparer.OrdinalIgnoreCase) { ["Federation"] = string.Empty };

        FederationPolicy policy = Capture(new ShiftingSettings([withValue, First], trigger: "Federation", once: false));

        policy.Failures.ShouldBe([Unsettled]);
    }

    /// <summary>
    /// The section's shape is judged from the copy, not from a second live read: the walk starts on an object, which turns
    /// into a scalar under it, and the copy settles on the scalar, which is refused alone, never alongside settings from
    /// the earlier object.
    /// </summary>
    [Fact]
    public void TheSectionShape_IsJudgedFromTheSettledCopy()
    {
        var scalar = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["Federation"] = "not-an-object" };
        var provider = new ShiftingSettings([First, scalar], trigger: "Federation:Middle:Value", once: true);

        FederationPolicy policy = Capture(provider);

        policy.Failures.ShouldBe(["Federation: is not a valid value."]);
        policy.Settings.ShouldBeEmpty();
    }

    [Fact]
    public async Task AHostWhoseSettingsNeverSettle_FailsStartup()
    {
        var settled = new SearchHostSetup().Settings.ToDictionary(StringComparer.OrdinalIgnoreCase);
        var withValue = new Dictionary<string, string?>(settled, StringComparer.OrdinalIgnoreCase) { ["Federation"] = string.Empty };

        Exception? failure = await StartAsync(settled, withValue, trigger: "Federation");

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe(Unsettled);
    }

    /// <summary>
    /// With writes off in every read, the write-only settings are not part of the effective configuration and are never
    /// read, so a change only to them (on every read) is not a change: the copy settles and a read-only host starts, as v1
    /// would.
    /// </summary>
    [Theory]
    [InlineData("Federation:Shards:0:WriteAuth:ClientId", "federation-writer", "federation-writer-rotated")]
    [InlineData("Federation:Writes:Comment", "first", "second")]
    public async Task WithWritesOff_AChangeOnlyToIgnoredWriteSettings_StillSettles(string key, string first, string second)
    {
        Dictionary<string, string?> one = WritesOff();
        one[key] = first;
        Dictionary<string, string?> two = new(one, StringComparer.OrdinalIgnoreCase) { [key] = second };

        Exception? failure = await StartAsync(one, two, trigger: key, triggerRead: false);

        failure.ShouldBeNull();
    }

    [Fact]
    public async Task WithWritesOff_AChangeOnlyToWriteRoles_StillSettles()
    {
        const string Key = $"Federation:Host:WriteRoles:{QualifiedWriteTests.WriterRole}:0";
        Dictionary<string, string?> one = WritesOff();
        Dictionary<string, string?> two = new(one, StringComparer.OrdinalIgnoreCase) { [Key] = "Observation" };

        Exception? failure = await StartAsync(one, two, trigger: Key, triggerRead: false);

        failure.ShouldBeNull();
    }

    /// <summary>
    /// A shard row that has read settings is present whether or not it also has <c>WriteAuth</c>, so with writes off adding
    /// or removing <c>WriteAuth</c> there is no change.
    /// </summary>
    [Fact]
    public async Task WithWritesOff_WriteAuthAddedAndRemovedOnAShardWithOtherSettings_StillSettles()
    {
        Dictionary<string, string?> with = WritesOff();
        with.Keys.ShouldContain(key => key.StartsWith("Federation:Shards:0:WriteAuth:", StringComparison.OrdinalIgnoreCase));
        Dictionary<string, string?> without = with.Where(s => !s.Key.StartsWith("Federation:Shards:0:WriteAuth", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(StringComparer.OrdinalIgnoreCase);

        Exception? failure = await StartAsync(with, without, trigger: "Federation:Shards:0:Id");

        failure.ShouldBeNull();
    }

    /// <summary>
    /// A shard row holding only <c>WriteAuth</c> is still a row to v1 (which refuses it), so with writes off its appearing
    /// and disappearing is a change, and a host whose settings keep doing that does not settle.
    /// </summary>
    [Fact]
    public async Task WithWritesOff_ARowHoldingOnlyWriteAuthAppearingAndDisappearing_FailsStartup()
    {
        Dictionary<string, string?> without = WritesOff();
        Dictionary<string, string?> with = new(without, StringComparer.OrdinalIgnoreCase)
        {
            ["Federation:Shards:2:WriteAuth:Type"] = "ManagedIdentity",
            ["Federation:Shards:2:WriteAuth:Resource"] = "https://fhir.example",
        };

        Exception? failure = await StartAsync(without, with, trigger: "Federation:Shards:0:Id");

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe(Unsettled);
    }

    /// <summary>The switch itself is never ignored: a host whose switch keeps flipping between reads does not settle.</summary>
    [Fact]
    public async Task AWriteSwitchThatFlipsBetweenReads_FailsStartup()
    {
        Dictionary<string, string?> off = WritesOff();
        Dictionary<string, string?> on = new(off, StringComparer.OrdinalIgnoreCase) { ["Federation:Writes:Enabled"] = "true" };

        Exception? failure = await StartAsync(off, on, trigger: "Federation:Writes:Enabled");

        failure.ShouldBeOfType<OptionsValidationException>().Message.ShouldBe(Unsettled);
    }

    // A valid seeded host with a write role and shard 0's write identity configured, and writes off.
    private static Dictionary<string, string?> WritesOff()
    {
        var setup = new SearchHostSetup();
        QualifiedWriteTests.Configure(setup, enabled: false);
        setup.Settings["Federation:Writes:Enabled"] = "false";
        return setup.Settings.ToDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Starts a seeded host whose settings move to the other generation each time <paramref name="trigger"/> is read,
    /// from the policy capture on (the builder reads the first generation undisturbed).
    /// </summary>
    /// <param name="triggerRead">Whether the trigger is expected to be read; a write-only setting is not read with writes off.</param>
    /// <returns>The startup failure, or <see langword="null"/> when the host started with a valid policy.</returns>
    private static async Task<Exception?> StartAsync(Dictionary<string, string?> first, Dictionary<string, string?> second, string trigger, bool triggerRead = true)
    {
        var setup = new SearchHostSetup();
        var provider = new ShiftingSettings([first, second], trigger, once: false, armed: false);
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            ((IConfigurationBuilder)builder.Configuration).Add(provider);
            builder.Services.AddSingleton(TestSpecifications.R4);
            builder.Services.AddSingleton<IShardClientFactory>(setup.Shards);
            builder.Services.AddSingleton(setup.Capabilities!);
            builder.AddPrimarySearch();
            provider.Arm();
            await using WebApplication host = builder.Build();
            host.UseRouting();
            host.UsePrimarySearchBudget();
            await host.StartAsync(TestContext.Current.CancellationToken);
            host.Services.GetRequiredService<FederationPolicy>().Failures.ShouldBeEmpty();
            if (triggerRead)
            {
                provider.Shifts.ShouldBeGreaterThan(1, "the trigger was read, and changed, on more than one read");
            }
            else
            {
                provider.Shifts.ShouldBe(0, "the trigger is never read");
            }
            await host.StopAsync(TestContext.Current.CancellationToken);
            return null;
        }
        catch (OptionsValidationException failure)
        {
            return failure;
        }
    }

    private static FederationPolicy Capture(IConfigurationSource provider) =>
        FederationPolicy.Capture(new ConfigurationBuilder().Add(provider).Build(), BuilderCaptures.None);

    /// <summary>
    /// Settings that move to the next generation each time <c>trigger</c> is read (or only the first time), swapping the
    /// data under a walk in progress, as a provider does before it signals a reload.
    /// </summary>
    private sealed class ShiftingSettings(
        IReadOnlyList<Dictionary<string, string?>> generations, string trigger, bool once, bool armed = true, bool raiseReload = false)
        : IConfigurationSource
    {
        private readonly Provider _provider = new(generations, trigger, once, armed, raiseReload);

        public int Shifts => _provider.Shifts;

        public IConfigurationProvider Build(IConfigurationBuilder builder) => _provider;

        public void Arm() => _provider.Armed = true;

        private sealed class Provider(
            IReadOnlyList<Dictionary<string, string?>> generations, string trigger, bool once, bool armed, bool raiseReload)
            : ConfigurationProvider
        {
            private int _generation;

            public bool Armed { get; set; } = armed;

            public int Shifts { get; private set; }

            public override void Load() => Data = new Dictionary<string, string?>(generations[_generation], StringComparer.OrdinalIgnoreCase);

            public override bool TryGet(string key, out string? value)
            {
                bool found = base.TryGet(key, out value);
                if (Armed && string.Equals(key, trigger, StringComparison.OrdinalIgnoreCase) && !(once && Shifts > 0))
                {
                    Shifts++;
                    _generation = (_generation + 1) % generations.Count;
                    Load();
                    if (raiseReload)
                    {
                        OnReload();
                    }
                }

                return found;
            }
        }
    }

    /// <summary>
    /// Two generations that alternate each time one of <c>fields</c> is read, as reloads landing between field reads would:
    /// the data is swapped, then the reload token is raised, as <see cref="ConfigurationProvider"/> reloads do.
    /// </summary>
    private sealed class AlternatingSettings(IReadOnlyList<Dictionary<string, string?>> generations, IReadOnlyCollection<string> fields)
        : IConfigurationSource
    {
        private readonly Provider _provider = new(generations, fields);

        public int Reloads => _provider.Reloads;

        public IConfigurationProvider Build(IConfigurationBuilder builder) => _provider;

        private sealed class Provider(IReadOnlyList<Dictionary<string, string?>> generations, IReadOnlyCollection<string> fields)
            : ConfigurationProvider
        {
            private int _generation;

            public int Reloads { get; private set; }

            public override void Load() => Data = new Dictionary<string, string?>(generations[_generation], StringComparer.OrdinalIgnoreCase);

            public override bool TryGet(string key, out string? value)
            {
                bool found = base.TryGet(key, out value);
                if (fields.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    _generation = (_generation + 1) % generations.Count;
                    Load();
                    Reloads++;
                    OnReload();
                }

                return found;
            }
        }
    }
}
