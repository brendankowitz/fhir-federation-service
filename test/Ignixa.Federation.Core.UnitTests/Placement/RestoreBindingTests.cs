using System.Globalization;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class RestoreBindingTests
{
    private static readonly ShardAlias East = ShardAlias.Parse("east");
    private static readonly RestoreOperation Operation = new(Guid.NewGuid(), RestoreOperationKind.RestoreToNew, Hash(1));

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(99)]
    public void Operation_RefusesAnUndefinedKind(int kind)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new RestoreOperation(Guid.NewGuid(), (RestoreOperationKind)kind, Hash(1)));
    }

    [Fact]
    public void Operation_RefusesAnEmptyIdOrMalformedDigest()
    {
        Should.Throw<ArgumentException>(() => new RestoreOperation(Guid.Empty, RestoreOperationKind.Replacement, Hash(1)));
        Should.Throw<ArgumentNullException>(() => new RestoreOperation(Guid.NewGuid(), RestoreOperationKind.Replacement, null!));
        Should.Throw<ArgumentException>(() => new RestoreOperation(Guid.NewGuid(), RestoreOperationKind.Replacement, "digest"));
    }

    [Fact]
    public void Operation_IsEqualOnlyToTheSameRequest()
    {
        new RestoreOperation(Operation.OperationId, RestoreOperationKind.RestoreToNew, Hash(1)).ShouldBe(Operation);
        new RestoreOperation(Operation.OperationId, RestoreOperationKind.InPlaceRestore, Hash(1)).ShouldNotBe(Operation);
        new RestoreOperation(Operation.OperationId, RestoreOperationKind.RestoreToNew, Hash(2)).ShouldNotBe(Operation);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Binding_RefusesAPositionBeforeEstablishmentClosureAndExclusion(long sequence)
    {
        Should.Throw<ArgumentException>(() => new RestoreBinding(East, Guid.NewGuid(), Operation, new RegisterPosition(sequence, Hash(2))));
    }

    [Fact]
    public void Binding_CarriesItsRecoveryOperationAndPosition()
    {
        Guid recoveryId = Guid.NewGuid();
        RegisterPosition position = new(4, Hash(2));

        RestoreBinding binding = new(East, recoveryId, Operation, position);

        binding.Shard.ShouldBe(East);
        binding.RecoveryId.ShouldBe(recoveryId);
        binding.Operation.ShouldBe(Operation);
        binding.Position.ShouldBe(position);
    }

    [Fact]
    public void Binding_RefusesAnEmptyRecoveryIdOrMissingParts()
    {
        RegisterPosition position = new(4, Hash(2));

        Should.Throw<ArgumentException>(() => new RestoreBinding(East, Guid.Empty, Operation, position));
        Should.Throw<ArgumentNullException>(() => new RestoreBinding(null!, Guid.NewGuid(), Operation, position));
        Should.Throw<ArgumentNullException>(() => new RestoreBinding(East, Guid.NewGuid(), null!, position));
        Should.Throw<ArgumentNullException>(() => new RestoreBinding(East, Guid.NewGuid(), Operation, null!));
    }

    private static string Hash(int n) => n.ToString("x64", CultureInfo.InvariantCulture);
}
