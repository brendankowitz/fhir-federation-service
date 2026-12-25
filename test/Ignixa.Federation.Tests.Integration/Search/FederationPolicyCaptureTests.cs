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

    [Fact]
    public void AChangeDuringTheWalk_SettlesOnTheNewGeneration_NeverAMixture()
    {
        var provider = new ShiftingSettings([First, Second], trigger: "Federation:Middle:Value", once: true);

        FederationPolicy policy = Capture(provider);

        provider.Shifts.ShouldBe(1, "the walk crossed the change");
        policy.Settings.OrderBy(s => s.Key, StringComparer.Ordinal).ShouldBe(
            [KeyValuePair.Create("Alpha:Value", (string?)"a2"), KeyValuePair.Create("Middle:Value", (string?)"m2"), KeyValuePair.Create("Omega:Value", (string?)"o2")]);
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
        var setup = new SearchHostSetup();
        var settled = setup.Settings.ToDictionary(StringComparer.OrdinalIgnoreCase);
        var withValue = new Dictionary<string, string?>(settled, StringComparer.OrdinalIgnoreCase) { ["Federation"] = string.Empty };
        var provider = new ShiftingSettings([settled, withValue], trigger: "Federation", once: false, armed: false);

        OptionsValidationException failure = await Should.ThrowAsync<OptionsValidationException>(async () =>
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
        });

        failure.Message.ShouldBe(Unsettled);
    }

    private static FederationPolicy Capture(ShiftingSettings provider) =>
        FederationPolicy.Capture(new ConfigurationBuilder().Add(provider).Build(), [], readTransport: () => null);

    /// <summary>
    /// Settings that move to the next generation each time <c>trigger</c> is read (or only the first time), swapping the
    /// data under a walk in progress, as a provider does before it signals a reload.
    /// </summary>
    private sealed class ShiftingSettings(
        IReadOnlyList<Dictionary<string, string?>> generations, string trigger, bool once, bool armed = true) : IConfigurationSource
    {
        private readonly Provider _provider = new(generations, trigger, once, armed);

        public int Shifts => _provider.Shifts;

        public IConfigurationProvider Build(IConfigurationBuilder builder) => _provider;

        public void Arm() => _provider.Armed = true;

        private sealed class Provider(IReadOnlyList<Dictionary<string, string?>> generations, string trigger, bool once, bool armed)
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
                }

                return found;
            }
        }
    }
}
