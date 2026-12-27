using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Placement.Sql.Units;
using Shouldly;

namespace Ignixa.Federation.Placement.Sql.UnitTests;

/// <summary>
/// The SQL unit opener refuses to start without an evidence writer: every effective change must reach durable evidence
/// before COMMIT, so a store that cannot write evidence must never open a unit.
/// </summary>
public sealed class SqlPlacementUnitsStartupTests
{
    private const string ConnectionString = "Server=127.0.0.1,1;Database=placement;User ID=runtime;Password=unused;";

    [Fact]
    public void WithoutAnEvidenceWriter_TheStoreRefusesToStart()
    {
        InvalidOperationException refused = Should.Throw<InvalidOperationException>(() =>
            new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), "federation-key-1", TimeSpan.FromSeconds(5), writer: null));

        refused.Message.ShouldBe(SqlPlacementUnits.NoEvidenceWriter);
    }

    [Fact]
    public void WithAnEvidenceWriter_TheStoreStarts()
    {
        Should.NotThrow(() =>
            new SqlPlacementUnits(ConnectionString, "placement", Guid.NewGuid(), "federation-key-1", TimeSpan.FromSeconds(5), new NoWriter()));
    }

    // Only construction is under test; nothing is ever appended.
    private sealed class NoWriter : IEvidenceWriter
    {
        public Task<EvidenceReceipt> AppendAsync(EvidenceRecord record, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ManifestReceipt> AppendManifestAsync(EvidenceManifest manifest, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<(EvidenceManifest Manifest, ManifestReceipt Receipt)?> GetManifestAsync(Guid attemptId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<EvidenceRecord> ReadRecordAsync(EvidenceReceipt receipt, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SealReceipt> AppendSealAsync(CommitSeal seal, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SealReceipt?> VerifySealAsync(Guid attemptId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
