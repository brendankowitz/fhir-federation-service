using Ignixa.Federation.Core.Search;
using Ignixa.Specification.ValueSets.Normative;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Search.TestSearch;

namespace Ignixa.Federation.Core.UnitTests.Search;

/// <summary>
/// <see cref="SearchCertification.MaxTokenAlternatives"/>: optional and unbounded by default, positive, and certified only
/// with token alternatives; the five-argument constructor stays and binds without a bound.
/// </summary>
public sealed class SearchCertificationTokenBoundTests
{
    [Fact]
    public void TheFiveArgumentConstructor_HasNoBound() =>
        new SearchCertification(AllModifiers, AllTypes, AllTypes, [], AllPaths).MaxTokenAlternatives.ShouldBeNull();

    [Fact]
    public void ABound_IsKept() =>
        new SearchCertification(AllModifiers, AllTypes, AllTypes, [], AllPaths, maxTokenAlternatives: 3).MaxTokenAlternatives.ShouldBe(3);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ABoundThatIsNotPositive_IsRefused(int bound) =>
        Should.Throw<ArgumentException>(() => new SearchCertification(AllModifiers, AllTypes, AllTypes, [], AllPaths, bound))
            .ParamName.ShouldBe("maxTokenAlternatives");

    [Fact]
    public void ABoundWithoutTokenAlternatives_IsRefused() =>
        Should.Throw<ArgumentException>(() => new SearchCertification(
            AllModifiers, AllTypes, [.. AllTypes.Where(t => t != SearchParamType.Token)], [], AllPaths, maxTokenAlternatives: 3))
            .ParamName.ShouldBe("maxTokenAlternatives");
}
