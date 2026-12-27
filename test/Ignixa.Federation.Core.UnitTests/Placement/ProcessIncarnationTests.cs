using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class ProcessIncarnationTests
{
    [Fact]
    public void Construction_RefusesAnEmptyValue()
    {
        Should.Throw<ArgumentException>(() => new ProcessIncarnation(Guid.Empty));
        Guid value = Guid.NewGuid();
        new ProcessIncarnation(value).ShouldBe(new ProcessIncarnation(value));
    }

    [Fact]
    public void New_ReturnsAFreshNonemptyValueEachCall()
    {
        ProcessIncarnation first = ProcessIncarnation.New();
        ProcessIncarnation second = ProcessIncarnation.New();

        first.Value.ShouldNotBe(Guid.Empty);
        second.ShouldNotBe(first);
    }
}
