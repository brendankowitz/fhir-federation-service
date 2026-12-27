using Ignixa.Federation.Api.Continuations;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// The shared key ring's single readiness decision (design §7.4.1), over every combination of what a cycle can know.
/// Ready means this replica can redeem every link its peers issue; the gate stays open exactly while the key the provider
/// was last shown to serve is usable and not known exposed or unusable.
/// </summary>
public sealed class ContinuationKeyRingReadinessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, string, string, bool> Combinations()
    {
        var data = new TheoryData<string, string, string, bool>();
        foreach (string loaded in new[] { "none", "expired", "ends-now", "valid" })
        {
            foreach (string behind in new[] { "caught-up", "behind" })
            {
                foreach (string outcome in Enum.GetNames<KeyRingOutcome>())
                {
                    foreach (bool warned in new[] { false, true })
                    {
                        data.Add(loaded, behind, outcome, warned);
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Combinations))]
    public void ReadinessAndTheGate_FollowFromWhatTheCycleKnows(string loaded, string behind, string outcomeName, bool warned)
    {
        KeyRingOutcome outcome = Enum.Parse<KeyRingOutcome>(outcomeName);
        DateTimeOffset? loadedUntil = loaded switch
        {
            "valid" => Now + TimeSpan.FromHours(1),
            "expired" => Now - TimeSpan.FromSeconds(1),
            "ends-now" => Now,
            _ => null,
        };
        var state = new KeyRingState(
            loadedUntil,
            behind == "behind" ? "Data Protection hasn't loaded the current key yet." : null,
            outcome,
            null,
            warned ? ["A key ring certificate has expired or expires within 30 days."] : []);

        (HealthCheckResult readiness, DateTimeOffset? gateUntil) = ContinuationKeyRingReadiness.Decide(state, Now);

        // The gate: closed for a key known exposed or unusable; otherwise open until the loaded key ends.
        gateUntil.ShouldBe(outcome is KeyRingOutcome.Exposed or KeyRingOutcome.NoUsableKey ? null : loadedUntil);

        // Ready only when it can redeem its peers' links: a valid loaded key, not known to lag, and no known exposure or
        // unusable key. An outage (marker missing, cycle failed) never clears a known lag.
        bool canRedeemPeersLinks = loaded == "valid" && behind == "caught-up"
            && outcome is KeyRingOutcome.Checked or KeyRingOutcome.NotProvisioned or KeyRingOutcome.Failed;
        HealthStatus expected = !canRedeemPeersLinks ? HealthStatus.Unhealthy
            : outcome != KeyRingOutcome.Checked || warned ? HealthStatus.Degraded
            : HealthStatus.Healthy;
        readiness.Status.ShouldBe(expected);
        if (expected != HealthStatus.Healthy)
        {
            readiness.Description.ShouldNotBeNullOrWhiteSpace();
        }
    }
}
