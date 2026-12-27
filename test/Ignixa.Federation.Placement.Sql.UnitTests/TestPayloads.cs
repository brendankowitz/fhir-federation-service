using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Ledger;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>Sealed claim-facts payloads with chosen bytes, for rules that compare payloads and never open them.</summary>
internal static class TestPayloads
{
    /// <summary>Seals an empty plaintext to exactly <paramref name="ciphertext"/> under <paramref name="keyVersion"/>.</summary>
    public static ProtectedPayload Sealed(int keyVersion, params byte[] ciphertext) =>
        ProtectedPayload.Seal(new FixedProtector(ciphertext), keyVersion, [], []);

    private sealed class FixedProtector(byte[] output) : IReplayFactProtector
    {
        public int CurrentKeyVersion => 1;

        public byte[] Seal(int keyVersion, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData) => [.. output];

        public byte[] Open(int keyVersion, ReadOnlySpan<byte> sealedFacts, ReadOnlySpan<byte> associatedData) =>
            throw new NotSupportedException("These payloads are compared, never opened.");
    }
}
