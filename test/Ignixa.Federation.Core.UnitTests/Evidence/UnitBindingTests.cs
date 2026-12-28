using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>unitBinding is a digest over the ordered membership of protected record keys, never raw identifiers.</summary>
public sealed class UnitBindingTests
{
    private static readonly Target Target = new(ShardAlias.Parse("k7q2"), 1, 1);
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 1, 2, 3, TimeSpan.Zero);
    private static readonly string KeyA = new('a', 64);
    private static readonly string KeyB = new('b', 64);

    [Fact]
    public void Compute_MatchesTheFramedDigestVector()
    {
        EvidenceDraft[] drafts = [Draft(EvidenceStream.Placement, KeyA, "Assigned", 3), Draft(EvidenceStream.Ledger, KeyB, "Claimed", 1)];

        EvidenceManifest.ComputeUnitBinding(drafts).ShouldBe(Vector(
            ("placement", KeyA, 3, "Assigned"),
            ("ledger", KeyB, 1, "Claimed")));
    }

    [Fact]
    public void Compute_DependsOnlyOnTheOrderedLogicalMembership()
    {
        EvidenceDraft[] drafts = [Draft(EvidenceStream.Placement, KeyA, "Assigned", 3), Draft(EvidenceStream.Ledger, KeyB, "Claimed", 1)];
        string binding = EvidenceManifest.ComputeUnitBinding(drafts);

        // Activation, time and facts are not membership: a restarted unit with the same frozen changes binds the same.
        EvidenceManifest.ComputeUnitBinding(
        [
            Draft(EvidenceStream.Placement, KeyA, "Assigned", 3, Guid.NewGuid(), Now.AddMinutes(1), new Dictionary<string, string> { ["x"] = "y" }),
            Draft(EvidenceStream.Ledger, KeyB, "Claimed", 1, Guid.NewGuid()),
        ]).ShouldBe(binding);

        string[] variants =
        [
            EvidenceManifest.ComputeUnitBinding([drafts[1], drafts[0]]),
            EvidenceManifest.ComputeUnitBinding([drafts[0]]),
            EvidenceManifest.ComputeUnitBinding([Draft(EvidenceStream.Ledger, KeyA, "Claimed", 3), drafts[1]]),
            EvidenceManifest.ComputeUnitBinding([Draft(EvidenceStream.Placement, new string('c', 64), "Assigned", 3), drafts[1]]),
            EvidenceManifest.ComputeUnitBinding([Draft(EvidenceStream.Placement, KeyA, "Assigned", 4), drafts[1]]),
            EvidenceManifest.ComputeUnitBinding([Draft(EvidenceStream.Placement, KeyA, "Committed", 3), drafts[1]]),
        ];

        variants.ShouldNotContain(binding);
        variants.Distinct(StringComparer.Ordinal).Count().ShouldBe(variants.Length);
    }

    [Fact]
    public void Compute_RefusesAnEmptyOrNullMembership()
    {
        Should.Throw<ArgumentException>(() => EvidenceManifest.ComputeUnitBinding([]));
        Should.Throw<ArgumentNullException>(() => EvidenceManifest.ComputeUnitBinding(null!));
        Should.Throw<ArgumentException>(() => EvidenceManifest.ComputeUnitBinding([null!]));
    }

    private static EvidenceDraft Draft(
        EvidenceStream stream,
        string key,
        string transition,
        long sequence,
        Guid? activation = null,
        DateTimeOffset? utc = null,
        IReadOnlyDictionary<string, string>? facts = null) =>
        new(stream, key, transition, Target, activation ?? Guid.Parse("11111111-2222-3333-4444-555555555555"), sequence,
            utc ?? Now, facts ?? new Dictionary<string, string>());

    // Independent oracle: SHA-256 over big-endian uint32 length-prefixed fields: the domain, then per member the
    // stream name, the record key bytes, the big-endian int64 sequence and the transition.
    private static string Vector(params (string Stream, string Key, long Sequence, string Transition)[] members)
    {
        var fields = new List<byte[]> { Encoding.UTF8.GetBytes("Ignixa.Federation/unitBinding/v1") };
        foreach ((string stream, string key, long sequence, string transition) in members)
        {
            byte[] seq = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(seq, sequence);
            fields.AddRange([Encoding.UTF8.GetBytes(stream), Convert.FromHexString(key), seq, Encoding.UTF8.GetBytes(transition)]);
        }

        using var buffer = new MemoryStream();
        byte[] length = new byte[4];
        foreach (byte[] field in fields)
        {
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)field.Length);
            buffer.Write(length);
            buffer.Write(field);
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }
}
