using System.Security.Cryptography;
using Ignixa.Federation.Api.Continuations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// The continuation key gate (design §7.4.1): what a caller is told when the ring can't be used now (retry: 503) and when
/// a link's key is revoked (never: 400).
/// </summary>
public sealed class ContinuationKeyGateTests
{
    private static readonly KeyRingState Open = new(
        DateTimeOffset.UtcNow + TimeSpan.FromHours(1), null, KeyRingOutcome.Checked, null, [], RevocationRecordState.NotConfigured);

    private static readonly KeyRingState Closed = new(null, null, KeyRingOutcome.NoUsableKey, "No usable key.", [], RevocationRecordState.NotConfigured);

    [Fact]
    public void ClosedGate_RefusesToIssue_AsRetryable()
    {
        (ContinuationKeyGate gate, _) = Gate();
        gate.Publish(Closed);

        Should.Throw<ContinuationKeysUnavailableException>(() => gate.CreateProtector("test").Protect([1]));
    }

    [Fact]
    public void RevokedServingKey_RefusesToIssue_AsRetryable_AndItsLinksAsInvalid()
    {
        (ContinuationKeyGate gate, IDataProtector protector) = Gate();
        gate.Publish(Open);
        byte[] link = protector.Protect([1]);
        gate.ObserveRevocations([ContinuationKeyGate.KeyId(link).ShouldNotBeNull()]);

        // The provider still serves the revoked key: no link is issued under it, and the caller may retry once a
        // successor loads.
        Should.Throw<ContinuationKeysUnavailableException>(() => protector.Protect([1]));

        // A link under it is refused for good, whether the gate is open or closed.
        Should.Throw<CryptographicException>(() => protector.Unprotect(link)).ShouldNotBeOfType<ContinuationKeysUnavailableException>();
        gate.Publish(Closed);
        Should.Throw<CryptographicException>(() => protector.Unprotect(link)).ShouldNotBeOfType<ContinuationKeysUnavailableException>();
    }

    [Fact]
    public void ClosedGate_RefusesAnUnrevokedLink_AsRetryable()
    {
        (ContinuationKeyGate gate, IDataProtector protector) = Gate();
        gate.Publish(Open);
        byte[] link = protector.Protect([1]);
        protector.Unprotect(link).ShouldBe([1]);

        gate.Publish(Closed);

        Should.Throw<ContinuationKeysUnavailableException>(() => protector.Unprotect(link));
    }

    private static (ContinuationKeyGate Gate, IDataProtector Protector) Gate()
    {
        var gate = new ContinuationKeyGate(new EphemeralDataProtectionProvider());
        return (gate, gate.CreateProtector("test"));
    }
}
