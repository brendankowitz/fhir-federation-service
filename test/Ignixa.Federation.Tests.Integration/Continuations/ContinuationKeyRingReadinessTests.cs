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

    private const string DamagedText = "Revocation record entry revoked-x.json is damaged; it is honoured from its name.";

    public static TheoryData<string, string, string, bool, string, bool, bool> Combinations()
    {
        var data = new TheoryData<string, string, string, bool, string, bool, bool>();
        foreach (string loaded in new[] { "none", "expired", "ends-now", "valid" })
        {
            foreach (string behind in new[] { "caught-up", "behind" })
            {
                foreach (string outcome in Enum.GetNames<KeyRingOutcome>())
                {
                    foreach (bool warned in new[] { false, true })
                    {
                        foreach (string record in Enum.GetNames<RevocationRecordStatus>())
                        {
                            foreach (bool reconciled in new[] { false, true })
                            {
                                foreach (bool damaged in new[] { false, true })
                                {
                                    data.Add(loaded, behind, outcome, warned, record, reconciled, damaged);
                                }
                            }
                        }
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Combinations))]
    public void ReadinessAndTheGate_FollowFromWhatTheCycleKnows(
        string loaded, string behind, string outcomeName, bool warned, string recordName, bool reconciledSinceStart, bool damaged)
    {
        KeyRingOutcome outcome = Enum.Parse<KeyRingOutcome>(outcomeName);
        RevocationRecordStatus record = Enum.Parse<RevocationRecordStatus>(recordName);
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
            warned ? ["A key ring certificate has expired or expires within 30 days."] : [],
            new RevocationRecordState(record, reconciledSinceStart, record is RevocationRecordStatus.Read or RevocationRecordStatus.NotConfigured ? null : "The revocation record can't be used.")
            {
                Damaged = damaged ? DamagedText : null,
            });

        (HealthCheckResult readiness, DateTimeOffset? gateUntil) = ContinuationKeyRingReadiness.Decide(state, Now);

        // The record keeps no key honoured while an entry can't be trusted, or until it has been reconciled since start (a
        // restored ring may have reinstated a revoked key). Once reconciled, an unreadable record is an outage like the ring's.
        bool recordTrusted = record == RevocationRecordStatus.NotConfigured
            || (reconciledSinceStart && record is RevocationRecordStatus.Read or RevocationRecordStatus.Unavailable);

        // The gate: closed for a key known exposed or unusable, or an untrusted record; otherwise open until the loaded key ends.
        gateUntil.ShouldBe(outcome is KeyRingOutcome.Exposed or KeyRingOutcome.NoUsableKey || !recordTrusted ? null : loadedUntil);

        // Ready only when it can redeem its peers' links and refuses every revoked key: a valid loaded key, not known to lag,
        // no known exposure or unusable key, and a trusted record. An outage (marker missing, cycle failed) never clears a
        // known lag. A record that isn't configured, or is unavailable after reconciling, leaves it ready but Degraded.
        bool canRedeemPeersLinks = loaded == "valid" && behind == "caught-up" && recordTrusted
            && outcome is KeyRingOutcome.Checked or KeyRingOutcome.NotProvisioned or KeyRingOutcome.Failed;
        // A damaged entry honoured from its name changes nothing about what is refused; it only needs an operator.
        HealthStatus expected = !canRedeemPeersLinks ? HealthStatus.Unhealthy
            : outcome != KeyRingOutcome.Checked || warned || damaged || record != RevocationRecordStatus.Read ? HealthStatus.Degraded
            : HealthStatus.Healthy;
        readiness.Status.ShouldBe(expected);
        if (expected != HealthStatus.Healthy)
        {
            readiness.Description.ShouldNotBeNullOrWhiteSpace();

            // Every condition that needs an operator is named whatever the status; it never changes the status.
            if (warned)
            {
                readiness.Description.ShouldContain("certificate");
            }
        }

        // Degraded names every reason, so one condition never hides another (an unset record, a ring warning, a damaged entry).
        if (expected == HealthStatus.Degraded)
        {
            string description = readiness.Description!;
            if (warned && outcome == KeyRingOutcome.Checked)
            {
                description.ShouldContain("certificate");
            }

            if (damaged)
            {
                description.ShouldContain(DamagedText);
            }

            if (record == RevocationRecordStatus.NotConfigured)
            {
                description.ShouldContain("RevocationsPath");
            }
        }
    }
}
