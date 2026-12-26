using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

public sealed class PlacementKeyTests
{
    // Golden values computed independently from the IPK1 framing: each field is a uint32 big-endian length then its
    // UTF-8 bytes, in the order "IPK1", kind, scope[, type, id]. The encoding is a persisted compatibility contract.
    private const string EastPartition = "0000000449504b3100000009706172746974696f6e0000000465617374";
    private const string EastPatientA1 =
        "0000000449504b31000000087265736f7572636500000004656173740000000750617469656e74000000024131";

    [Fact]
    public void Partition_FramesMagicKindAndScope()
    {
        PlacementKey key = PlacementKey.CreatePartition(PlacementScope.Parse("east"));

        key.Value.ShouldBe(EastPartition);
        key.Kind.ShouldBe(PlacementKeyKind.Partition);
    }

    [Fact]
    public void Resource_FramesMagicKindScopeTypeAndId()
    {
        PlacementKey key = Resource("east", "Patient", "A1");

        key.Value.ShouldBe(EastPatientA1);
        key.Kind.ShouldBe(PlacementKeyKind.Resource);
    }

    [Theory]
    [InlineData(EastPartition, PlacementKeyKind.Partition)]
    [InlineData(EastPatientA1, PlacementKeyKind.Resource)]
    public void Parse_RoundTripsTheCanonicalValue(string value, PlacementKeyKind kind)
    {
        PlacementKey parsed = PlacementKey.Parse(value);

        parsed.Value.ShouldBe(value);
        parsed.Kind.ShouldBe(kind);
    }

    [Fact]
    public void Parse_EqualsTheKeyItWasFormattedFrom()
    {
        PlacementKey created = Resource("east", "Patient", "A1");

        PlacementKey.Parse(created.Value).ShouldBe(created);
    }

    [Fact]
    public void Keys_AreCaseSensitiveInScopeAndId()
    {
        PlacementKey.CreatePartition(PlacementScope.Parse("east")).ShouldNotBe(PlacementKey.CreatePartition(PlacementScope.Parse("East")));
        Resource("east", "Patient", "A1").ShouldNotBe(Resource("east", "Patient", "a1"));
    }

    [Fact]
    public void Keys_InDifferentScopes_AreDistinct()
    {
        Resource("east", "Patient", "A").ShouldNotBe(Resource("west", "Patient", "A"));
    }

    [Fact]
    public void Keys_OfDifferentKinds_AreDistinctEvenWhenTheTextCouldAlign()
    {
        // Framing keeps a partition scope from colliding with a resource key whose fields concatenate to the same text.
        PlacementKey.CreatePartition(PlacementScope.Parse("ePatientA")).ShouldNotBe(Resource("e", "Patient", "A"));
    }

    [Fact]
    public void DotIds_AreValidAndDistinct()
    {
        PlacementKey dot = Resource("east", "Practitioner", ".");
        PlacementKey dotDot = Resource("east", "Practitioner", "..");

        PlacementKey.Parse(dot.Value).ShouldBe(dot);
        PlacementKey.Parse(dotDot.Value).ShouldBe(dotDot);
        dot.ShouldNotBe(dotDot);
    }

    [Fact]
    public void MaximumLengthFields_FitTheKey()
    {
        PlacementKey key = Resource(new string('s', 64), "T" + new string('t', 63), new string('i', 64));

        PlacementKey.Parse(key.Value).ShouldBe(key);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("A-z.0_9")]
    [InlineData(".")]
    [InlineData("..")]
    public void Scope_AcceptsProvisionedAscii(string value)
    {
        PlacementScope.Parse(value).Value.ShouldBe(value);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" east")]
    [InlineData("east ")]
    [InlineData("ea st")]
    [InlineData("east/1")]
    [InlineData("\u00ebast")]
    public void Scope_RejectsTextOutsideTheProvisionedAlphabet(string value)
    {
        Should.Throw<ArgumentException>(() => PlacementScope.Parse(value));
        PlacementScope.TryParse(value, out PlacementScope? scope).ShouldBeFalse();
        scope.ShouldBeNull();
    }

    [Fact]
    public void Scope_RejectsMoreThan64Characters()
    {
        PlacementScope.TryParse(new string('s', 64), out _).ShouldBeTrue();
        Should.Throw<ArgumentException>(() => PlacementScope.Parse(new string('s', 65)));
    }

    [Fact]
    public void Scope_RejectsNull()
    {
        Should.Throw<ArgumentException>(() => PlacementScope.Parse(null!));
        PlacementScope.TryParse(null, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("0000000449504B3100000009706172746974696F6E0000000465617374")]
    [InlineData("0000000449504b3100000009706172746974696f6e000000046561737")]
    [InlineData("zz00000449504b3100000009706172746974696f6e0000000465617374")]
    public void Parse_RejectsNonCanonicalHex(string value)
    {
        Should.Throw<ArgumentException>(() => PlacementKey.Parse(value));
    }

    [Fact]
    public void Parse_RejectsNull()
    {
        Should.Throw<ArgumentNullException>(() => PlacementKey.Parse(null!));
    }

    [Theory]
    [InlineData("wrong magic", "IPK2", "partition", "east")]
    [InlineData("unknown kind", "IPK1", "tenant", "east")]
    [InlineData("deferred patient kind", "IPK1", "patient", "east", "Patient", "A")]
    [InlineData("kind is case-sensitive", "IPK1", "Partition", "east")]
    [InlineData("partition with extra fields", "IPK1", "partition", "east", "Patient", "A")]
    [InlineData("resource without type and id", "IPK1", "resource", "east")]
    [InlineData("resource without id", "IPK1", "resource", "east", "Patient")]
    [InlineData("magic only", "IPK1")]
    [InlineData("empty scope", "IPK1", "partition", "")]
    [InlineData("scope over 64 characters", "IPK1", "partition", "sssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssssss")]
    [InlineData("lowercase type", "IPK1", "resource", "east", "patient", "A")]
    [InlineData("id with a slash", "IPK1", "resource", "east", "Patient", "A/B")]
    [InlineData("id over 64 characters", "IPK1", "resource", "east", "Patient", "iiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiii")]
    public void Parse_RejectsInvalidFraming(string because, params string[] fields)
    {
        Should.Throw<ArgumentException>(() => PlacementKey.Parse(Frame(fields)), because);
    }

    [Fact]
    public void Parse_RejectsTrailingBytes()
    {
        Should.Throw<ArgumentException>(() => PlacementKey.Parse(EastPartition + "00"));
    }

    [Fact]
    public void Parse_RejectsATruncatedField()
    {
        Should.Throw<ArgumentException>(() => PlacementKey.Parse(EastPartition[..^2]));
    }

    [Fact]
    public void Parse_RejectsALengthPrefixPastTheEnd()
    {
        // "IPK1", then a length prefix of 0xFFFFFFFF with no data.
        Should.Throw<ArgumentException>(() => PlacementKey.Parse("0000000449504b31ffffffff"));
    }

    [Fact]
    public void Parse_RejectsNonAsciiScopeBytes()
    {
        // A scope of the two UTF-8 bytes of U+00E9: well-formed UTF-8, outside the provisioned alphabet.
        Should.Throw<ArgumentException>(() => PlacementKey.Parse(Frame("IPK1", "partition") + "00000002c3a9"));
    }

    [Fact]
    public void Parse_RejectsMalformedUtf8()
    {
        Should.Throw<ArgumentException>(() => PlacementKey.Parse(Frame("IPK1", "partition") + "00000001ff"));
    }

    [Fact]
    public void Parse_RejectsMoreThan256Bytes()
    {
        // 257 bytes: the cap is checked before the fields are read. The input is otherwise well-formed lowercase hex,
        // so only the cap yields this diagnostic; without it, parsing would fail later on the scope field.
        string value = Frame("IPK1", "partition") + "000000e8" + Convert.ToHexStringLower(new byte[232]);
        (value.Length / 2).ShouldBe(257);

        Should.Throw<ArgumentException>(() => PlacementKey.Parse(value)).Message.ShouldContain("at most 256 bytes");
    }

    [Fact]
    public void ToString_DoesNotRevealTheKey()
    {
        PlacementKey key = Resource("east", "Patient", "A1");

        string text = key.ToString();

        text.ShouldNotContain(key.Value);
        text.ShouldNotContain("east");
        text.ShouldNotContain("A1");
    }

    internal static PlacementKey Resource(string scope, string type, string id) =>
        PlacementKey.CreateResource(PlacementScope.Parse(scope), ResourceType.Parse(type), ResourceId.Parse(id));

    private static string Frame(params string[] fields)
    {
        var bytes = new List<byte>();
        foreach (string field in fields)
        {
            byte[] data = System.Text.Encoding.UTF8.GetBytes(field);
            byte[] length = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
            bytes.AddRange(length);
            bytes.AddRange(data);
        }

        return Convert.ToHexStringLower([.. bytes]);
    }
}
