using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Shards.TestShards;

namespace Ignixa.Federation.Core.UnitTests.Shards;

/// <summary>
/// The <c>Location</c> a backend answers a write with, normalized against the certified shard origin (vNext write
/// placement, HTTP contract): <c>{shardBaseUrl}/{type}/{id}</c>, with <c>/_history/{version}</c> when supplied.
/// </summary>
public sealed class ShardWriteLocationTests
{
    private static readonly ShardDescriptor Shard =
        Create(TestShards.Shard("east", "k7q2", "https://East.Example:443/fhir/", "https://east-private.example/r4")).Shards[0];

    private static readonly ResourceType Patient = ResourceType.Parse("Patient");

    [Theory]
    [InlineData("https://east.example/fhir/Patient/p1", "https://east.example/fhir/Patient/p1")]
    [InlineData("https://east.example/fhir/Patient/p1/_history/3", "https://east.example/fhir/Patient/p1/_history/3")]
    [InlineData("https://EAST.example:443/fhir/Patient/p1/_history/3", "https://east.example/fhir/Patient/p1/_history/3")]
    [InlineData("https://east-private.example/r4/Patient/p1/_history/2", "https://east.example/fhir/Patient/p1/_history/2")]
    [InlineData("Patient/p1/_history/1", "https://east.example/fhir/Patient/p1/_history/1")]
    [InlineData("Patient/p1", "https://east.example/fhir/Patient/p1")]
    [InlineData("/fhir/Patient/p1/_history/1", "https://east.example/fhir/Patient/p1/_history/1")]
    [InlineData("https://east.example/fhir/Patient/a.b-1/_history/v-2.0", "https://east.example/fhir/Patient/a.b-1/_history/v-2.0")]
    public void ALocationOnTheShard_IsNormalizedToItsCanonicalBase(string location, string expected)
    {
        ShardWriteLocation.TryNormalize(Shard, Patient, location, out string? normalized).ShouldBeTrue();
        normalized.ShouldBe(expected);
    }

    [Theory]
    [InlineData("https://west.example/fhir/Patient/p1")]
    [InlineData("https://east.example/other/Patient/p1")]
    [InlineData("https://east.example/fhir/extra/Patient/p1")]
    [InlineData("https://east.example:8443/fhir/Patient/p1")]
    [InlineData("http://east.example/fhir/Patient/p1")]
    [InlineData("https://user@east.example/fhir/Patient/p1")]
    [InlineData("https://east.example/fhir/Patient/p1?x=1")]
    [InlineData("https://east.example/fhir/Patient/p1#f")]
    [InlineData("https://east.example/fhir/Observation/p1")]
    [InlineData("https://east.example/fhir/Patient")]
    [InlineData("https://east.example/fhir/Patient/")]
    [InlineData("https://east.example/fhir/Patient/p1/_history")]
    [InlineData("https://east.example/fhir/Patient/p1/_history/")]
    [InlineData("https://east.example/fhir/Patient/p1/_history/3/x")]
    [InlineData("https://east.example/fhir/Patient/p%201")]
    [InlineData("https://east.example/fhir/Patient/..")]
    [InlineData("https://east.example/fhir/Patient/.")]
    [InlineData("https://east.example/fhir/../fhir/Patient/p1")]
    [InlineData("https://east.example/fhir//Patient/p1")]
    [InlineData("https://east.example/fhir//Patient/p1/_history/1")]
    [InlineData("https://east-private.example/r4//Patient/p1")]
    [InlineData("/fhir//Patient/p1")]
    [InlineData("https://east.example//fhir/Patient/p1")]
    [InlineData("https://east.example/fhir/Patient/p1/_history/..")]
    [InlineData("Observation/p1")]
    [InlineData("../Patient/p1")]
    [InlineData("//west.example/fhir/Patient/p1")]
    [InlineData("/other/Patient/p1")]
    [InlineData("Patient/p1 ")]
    [InlineData(" Patient/p1")]
    [InlineData("Patient\\p1")]
    [InlineData("")]
    [InlineData(null)]
    public void AMalformedOrForeignLocation_IsRejected(string? location)
    {
        ShardWriteLocation.TryNormalize(Shard, Patient, location, out string? normalized).ShouldBeFalse();
        normalized.ShouldBeNull();
    }

    [Fact]
    public void TheRequestedTypeIsCompared_Exactly()
    {
        ShardWriteLocation.TryNormalize(Shard, Patient, "https://east.example/fhir/patient/p1", out _).ShouldBeFalse();
    }
}
