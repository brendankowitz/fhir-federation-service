using System.Data.SqlTypes;
using System.Globalization;
using System.Text;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Core.UnitTests.Ledger;
using Shouldly;
using static Ignixa.Federation.Core.UnitTests.Evidence.EvidenceRecordCodecTests;

namespace Ignixa.Federation.Core.UnitTests.Evidence;

/// <summary>
/// The manifest's canonical bytes (<see cref="EvidenceManifest.Encode"/>), its strict decoder and the unit caps.
/// </summary>
/// <remarks>
/// The known-answer vector is evidence format version 1, a stable candidate (see <see cref="EvidenceFormat"/>): until the
/// final freeze it changes only by an explicit design ruling with an updated vector and an impact assessment, and it is
/// immutable after it.
/// </remarks>
public sealed class EvidenceManifestCodecTests
{
    // KAT (changes only by an explicit v1 ruling): a ledger genesis member, a placement member whose predecessor another attempt
    // wrote (so that attempt is a dependency) and the next placement member on the same chain.
    private const string Kat =
        """{"formatVersion":1,"attemptId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","activationId":"bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb","unitBinding":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","members":[{"blobName":"attempts/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/ledger/dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd/0000000001.json","contentHash":"1111111111111111111111111111111111111111111111111111111111111111"},{"blobName":"attempts/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/placement/eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee/0000000003.json","contentHash":"3333333333333333333333333333333333333333333333333333333333333333","predecessor":{"blobName":"attempts/cccccccc-cccc-4ccc-8ccc-cccccccccccc/placement/eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee/0000000002.json","contentHash":"2222222222222222222222222222222222222222222222222222222222222222"}},{"blobName":"attempts/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/placement/eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee/0000000004.json","contentHash":"4444444444444444444444444444444444444444444444444444444444444444","predecessor":{"blobName":"attempts/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/placement/eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee/0000000003.json","contentHash":"3333333333333333333333333333333333333333333333333333333333333333"}}],"affectedKeys":[{"class":1,"keyed":"1111111111111111111111111111111111111111111111111111111111111111","keyId":"lineage-1","keyFormatVersion":1},{"class":2,"keyed":"2222222222222222222222222222222222222222222222222222222222222222","keyId":"lineage-1","keyFormatVersion":1},{"class":4,"keyed":"3333333333333333333333333333333333333333333333333333333333333333","keyId":"lineage-1","keyFormatVersion":1}],"dependencies":[{"attemptId":"cccccccc-cccc-4ccc-8ccc-cccccccccccc","contentHash":"5555555555555555555555555555555555555555555555555555555555555555"}]}""";

    private const string KatHash = "58a79a7f6f76c9b35965466f39801ea2c7d079ee0413dfd2e22f750299a74c60";

    private const string Lineage = "lineage-1";

    private static readonly Guid Attempt = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid Activation = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private static readonly Guid Prior = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");

    // Two predecessor attempts that SQL Server's uniqueidentifier order (last six bytes first) puts the other way round.
    private static readonly Guid FirstPredecessor = Guid.Parse("10000000-0000-4000-8000-000000000002");
    private static readonly Guid SecondPredecessor = Guid.Parse("20000000-0000-4000-8000-000000000001");
    private static readonly string Binding = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));

    [Fact]
    public void Caps_AreTheRuledBounds()
    {
        EvidenceManifest.MaxMembers.ShouldBe(8192);
        EvidenceManifest.MaxReliedOnDependencies.ShouldBe(64);
        EvidenceManifest.MaxAffectedKeys.ShouldBe(8192);
        PlacementLockSet.MaxKeys.ShouldBe(EvidenceManifest.MaxAffectedKeys);
    }

    [Fact]
    public void Encode_WritesTheKnownAnswer()
    {
        byte[] bytes = KatManifest().Encode();

        Encoding.UTF8.GetString(bytes).ShouldBe(Kat);
        Hash(bytes).ShouldBe(KatHash);
    }

    [Fact]
    public void Decode_ReadsTheKnownAnswer_BackIntoItsManifest()
    {
        EvidenceManifest expected = KatManifest();

        EvidenceManifest decoded = EvidenceManifest.Decode(Encoding.UTF8.GetBytes(Kat), new ManifestReceipt(Attempt, KatHash));

        decoded.AttemptId.ShouldBe(expected.AttemptId);
        decoded.ActivationId.ShouldBe(expected.ActivationId);
        decoded.UnitBinding.ShouldBe(expected.UnitBinding);
        decoded.Members.Select(m => (m.Receipt, m.Predecessor)).ShouldBe(expected.Members.Select(m => (m.Receipt, m.Predecessor)));
        decoded.AffectedKeys.Keys.ShouldBe(expected.AffectedKeys.Keys);
        decoded.Dependencies.ShouldBe(expected.Dependencies);
    }

    [Theory]
    [MemberData(nameof(NonCanonicalManifests))]
    public void Decode_RefusesANonCanonicalOrInvalidManifest_EvenUnderItsOwnHash(string reason, byte[] bytes)
    {
        ShouldBeMalformed(() => EvidenceManifest.Decode(bytes, new ManifestReceipt(Attempt, Hash(bytes))), reason);
    }

    public static StoredDocumentTheoryData NonCanonicalManifests()
    {
        string key1 = "{\"class\":1,\"keyed\":\"" + new string('1', 64) + "\",\"keyId\":\"lineage-1\",\"keyFormatVersion\":1}";
        string key2 = "{\"class\":2,\"keyed\":\"" + new string('2', 64) + "\",\"keyId\":\"lineage-1\",\"keyFormatVersion\":1}";
        string dependency = "{\"attemptId\":\"cccccccc-cccc-4ccc-8ccc-cccccccccccc\",\"contentHash\":\"" + new string('5', 64) + "\"}";
        string externalPredecessor = ",\"predecessor\":{\"blobName\":\"attempts/cccccccc-cccc-4ccc-8ccc-cccccccccccc/placement/"
            + new string('e', 64) + "/0000000002.json\",\"contentHash\":\"" + new string('2', 64) + "\"}";

        // Reserved control keys (#180, Addendum 14): a well-formed class-5 and class-6 entry, so that where each is placed,
        // and not its shape, is all the decoder can refuse. Each case below changes the known-answer bytes in one place.
        string control5 = "{\"class\":5,\"keyed\":\"" + new string('4', 64) + "\",\"keyId\":\"lineage-1\",\"keyFormatVersion\":1}";
        string control6 = "{\"class\":6,\"keyed\":\"" + new string('4', 64) + "\",\"keyId\":\"lineage-1\",\"keyFormatVersion\":1}";
        string lastAffected = "{\"class\":4,\"keyed\":\"" + new string('3', 64) + "\",\"keyId\":\"lineage-1\",\"keyFormatVersion\":1}";
        return new()
        {
            { "controlKeys after dependencies", Kat[..^1] + ",\"controlKeys\":[" + control5 + "]}" },
            { "controlKeys at the reserved position, with a well-formed class 5 entry", Kat.Replace(",\"dependencies\"", ",\"controlKeys\":[" + control5 + "],\"dependencies\"", StringComparison.Ordinal) },
            { "an empty controlKeys at the reserved position", Kat.Replace(",\"dependencies\"", ",\"controlKeys\":[],\"dependencies\"", StringComparison.Ordinal) },
            { "a class 6 entry in affectedKeys", Kat.Replace(lastAffected + "]", lastAffected + "," + control6 + "]", StringComparison.Ordinal) },
            { "a raw 0xFF byte in a blob name", StoredDocumentTheoryData.WithRawByte(Kat, "/ledger/", 0xFF) },
            { "whitespace between tokens", Kat.Replace("\"members\":[", "\"members\": [", StringComparison.Ordinal) },
            { "a trailing newline", Kat + "\n" },
            { "a byte order mark", "\uFEFF" + Kat },
            { "a comment", Kat.Replace("\"members\":[", "\"members\":/*c*/[", StringComparison.Ordinal) },
            { "an unknown member", Kat.Replace("\"unitBinding\"", "\"extra\":1,\"unitBinding\"", StringComparison.Ordinal) },
            { "an unknown member in a member", Kat.Replace(new string('1', 64) + "\"}", new string('1', 64) + "\",\"extra\":1}", StringComparison.Ordinal) },
            { "a duplicate member", Kat.Replace("\"formatVersion\":1,", "\"formatVersion\":1,\"formatVersion\":1,", StringComparison.Ordinal) },
            { "reordered members", Swap(Kat, "\"attemptId\":\"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa\"", "\"activationId\":\"bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb\"") },
            { "a missing dependencies member", Kat[..Kat.IndexOf(",\"dependencies\"", StringComparison.Ordinal)] + "}" },
            { "an escaped blob name", Kat.Replace("/0000000001.json", "/000000000\\u0031.json", StringComparison.Ordinal) },
            { "a null predecessor", Kat.Replace(new string('1', 64) + "\"}", new string('1', 64) + "\",\"predecessor\":null}", StringComparison.Ordinal) },
            { "a format version from the future", Kat.Replace("\"formatVersion\":1", "\"formatVersion\":2", StringComparison.Ordinal) },
            { "an uppercase guid", Kat.Replace("\"bbbbbbbb-bbbb", "\"BBBBBBBB-BBBB", StringComparison.Ordinal) },
            { "an uppercase unit binding", Kat.Replace("0123456789abcdef\",\"members\"", "0123456789ABCDEF\",\"members\"", StringComparison.Ordinal) },
            { "a leading-zero class", Kat.Replace("\"class\":2,", "\"class\":02,", StringComparison.Ordinal) },
            { "a quoted class", Kat.Replace("\"class\":2,", "\"class\":\"2\",", StringComparison.Ordinal) },
            { "an undefined lock class", Kat.Replace("\"class\":4,", "\"class\":5,", StringComparison.Ordinal) },
            { "lock class zero", Kat.Replace("\"class\":1,", "\"class\":0,", StringComparison.Ordinal) },
            { "a lock class beyond int", Kat.Replace("\"class\":1,", "\"class\":4294967297,", StringComparison.Ordinal) },
            { "an unknown key format version", Kat.Replace("\"keyFormatVersion\":1}]", "\"keyFormatVersion\":2}]", StringComparison.Ordinal) },
            { "affected keys out of canonical order", Swap(Kat, key1, key2) },
            { "a duplicate affected key", Kat.Replace(key1, key1 + "," + key1, StringComparison.Ordinal) },
            { "affected keys from two lineages", Kat.Replace(key2, key2.Replace("lineage-1", "lineage-2", StringComparison.Ordinal), StringComparison.Ordinal) },
            { "no affected keys", Kat[..Kat.IndexOf("\"affectedKeys\":[", StringComparison.Ordinal)] + "\"affectedKeys\":[],\"dependencies\":[" + dependency + "]}" },
            { "no members", Kat[..Kat.IndexOf("\"members\":[", StringComparison.Ordinal)] + "\"members\":[]" + Kat[Kat.IndexOf(",\"affectedKeys\"", StringComparison.Ordinal)..] },
            { "a member of another attempt", Kat.Replace("aaaaaaaaaaaa/ledger/", "cccccccccccc/ledger/", StringComparison.Ordinal) },
            { "a genesis member with a predecessor", Kat.Replace(new string('1', 64) + "\"}", new string('1', 64) + "\"" + externalPredecessor.Replace("placement/", "ledger/", StringComparison.Ordinal) + "}", StringComparison.Ordinal) },
            { "a member after genesis without a predecessor", Kat.Replace(externalPredecessor, string.Empty, StringComparison.Ordinal) },
            { "an in-unit predecessor that is not the prior member", Kat.Replace("0000000003.json\",\"contentHash\":\"" + new string('3', 64) + "\"}}", "0000000003.json\",\"contentHash\":\"" + new string('6', 64) + "\"}}", StringComparison.Ordinal) },
            { "an external predecessor without its dependency", Kat.Replace("\"dependencies\":[" + dependency + "]", "\"dependencies\":[]", StringComparison.Ordinal) },
            { "a duplicate dependency", Kat.Replace(dependency, dependency + "," + dependency, StringComparison.Ordinal) },
            { "a dependency on its own attempt", Kat.Replace("]}", ",{\"attemptId\":\"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa\",\"contentHash\":\"" + new string('5', 64) + "\"}]}", StringComparison.Ordinal) },
            { "a blob name with a short sequence", Kat.Replace("/0000000001.json", "/000000001.json", StringComparison.Ordinal) },
            { "an uppercase content hash", Kat.Replace("\"contentHash\":\"1111", "\"contentHash\":\"AAAA", StringComparison.Ordinal) },
            { "trailing bytes", Kat + "{}" },
            { "a trailing comma", Kat[..^1] + ",}" },
            { "an array root", "[" + Kat + "]" },
            { "an empty document", string.Empty },
        };
    }

    [Fact]
    public void Decode_RefusesBytesWhoseHashIsNotTheReceipts()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Kat);

        ShouldBeMalformed(() => EvidenceManifest.Decode(bytes, new ManifestReceipt(Attempt, new string('0', 64))), "another hash");
    }

    [Fact]
    public void Decode_RefusesAManifestOfAnotherAttempt()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Kat);

        ShouldBeMalformed(() => EvidenceManifest.Decode(bytes, new ManifestReceipt(Prior, KatHash)), "the receipt names another attempt");
    }

    [Fact]
    public void Decode_RefusesADocumentOverTheCap()
    {
        byte[] bytes = new byte[EvidenceManifest.MaxManifestBytes + 1];

        ShouldBeMalformed(() => EvidenceManifest.Decode(bytes, new ManifestReceipt(Attempt, Hash(bytes))), "over the cap");
    }

    [Fact]
    public void Decode_ANullReceipt_IsAnArgumentError() =>
        Should.Throw<ArgumentNullException>(() => EvidenceManifest.Decode(Encoding.UTF8.GetBytes(Kat), null!));

    [Fact]
    public void Constructor_RefusesMoreMembersThanTheCap()
    {
        ManifestMember[] members = [.. Enumerable.Range(0, EvidenceManifest.MaxMembers + 1).Select(i => new ManifestMember(Genesis(i), null))];
        PlacementLockKey[] keys = [Key(PlacementLockClass.Ledger, 0)];

        new EvidenceManifest(Attempt, Activation, Binding, members[..EvidenceManifest.MaxMembers], keys, [])
            .Members.Count.ShouldBe(EvidenceManifest.MaxMembers);
        Should.Throw<ArgumentException>(() => new EvidenceManifest(Attempt, Activation, Binding, members, keys, []))
            .ParamName.ShouldBe("members");
    }

    [Theory]
    [InlineData("exact predecessors", null)]
    [InlineData("predecessors and relied-on, sorted", null)]
    [InlineData("64 relied-on", null)]
    [InlineData("Guid.CompareTo order", null)]
    [InlineData("65 relied-on", "dependencies")]
    [InlineData("unsorted", "dependencies")]
    [InlineData("SQL Server uniqueidentifier order", "dependencies")]
    [InlineData("a duplicate", "dependencies")]
    [InlineData("a self-reference", "dependencies")]
    [InlineData("a missing predecessor", "members")]
    [InlineData("a missing predecessor, replaced by a relied-on attempt", "members")]
    public void Dependencies_AreOneCanonicalSet_ThroughTheConstructorAndDecode(string dependencyCase, string? refusedParam)
    {
        ManifestReceipt[] dependencies = DependencyCase(dependencyCase);
        byte[] bytes = WithDependencies(dependencies);
        var receipt = new ManifestReceipt(Attempt, Hash(bytes));

        if (refusedParam is null)
        {
            new EvidenceManifest(Attempt, Activation, Binding, TwoChainMembers(), TwoChainKeys(), dependencies)
                .Dependencies.ShouldBe(dependencies);
            EvidenceManifest decoded = EvidenceManifest.Decode(bytes, receipt);
            decoded.Dependencies.ShouldBe(dependencies);
            decoded.Encode().ShouldBe(bytes);
        }
        else
        {
            Should.Throw<ArgumentException>(() =>
                    new EvidenceManifest(Attempt, Activation, Binding, TwoChainMembers(), TwoChainKeys(), dependencies))
                .ParamName.ShouldBe(refusedParam);
            ShouldBeMalformed(() => EvidenceManifest.Decode(bytes, receipt), dependencyCase);
        }
    }

    [Theory]
    [InlineData(3, 4, 64, true)]
    [InlineData(3, 4, 65, false)]
    [InlineData(70, 1, 64, true)]
    [InlineData(70, 1, 65, false)]
    public void ReliedOnDependencies_CountEachAttemptOnce_AndPredecessorAttemptsConsumeNoAllowance(
        int predecessorAttempts, int referencesPerAttempt, int reliedOn, bool accepted)
    {
        // Every chain's first member continues a chain a predecessor attempt wrote, and each predecessor attempt is
        // reached by several chains, so references outnumber attempts. The bound counts distinct attempts, and only
        // those that no member's predecessor names: 70 predecessor attempts plus 64 others is within it.
        ManifestMember[] members = [.. Enumerable.Range(0, predecessorAttempts * referencesPerAttempt).Select(chain => new ManifestMember(
            Receipt(Attempt, "placement", chain, 2), Receipt(AttemptOf((chain / referencesPerAttempt) + 1), "placement", chain, 1)))];
        ManifestReceipt[] dependencies = EvidenceManifest.CanonicalDependencyOrder([
            .. Enumerable.Range(1, predecessorAttempts).Select(i => Dependency(AttemptOf(i))),
            .. Enumerable.Range(1, reliedOn).Select(i => Dependency(ReliedOn(i))),
        ]);
        PlacementLockKey[] keys = [Key(PlacementLockClass.EvidenceHead, 0)];

        if (accepted)
        {
            var manifest = new EvidenceManifest(Attempt, Activation, Binding, members, keys, dependencies);
            byte[] bytes = manifest.Encode();
            EvidenceManifest.Decode(bytes, new ManifestReceipt(Attempt, Hash(bytes))).Dependencies.ShouldBe(dependencies);
            return;
        }

        Should.Throw<ArgumentException>(() => new EvidenceManifest(Attempt, Activation, Binding, members, keys, dependencies))
            .ParamName.ShouldBe("dependencies");

        // The same set as stored bytes: the accepted manifest with its sixty-fifth relied-on attempt appended in order.
        byte[] valid = new EvidenceManifest(Attempt, Activation, Binding, members, keys, dependencies[..^1]).Encode();
        byte[] stored = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(valid)[..^2]
            + FormattableString.Invariant($",{{\"attemptId\":\"{dependencies[^1].AttemptId:D}\",\"contentHash\":\"{dependencies[^1].ContentHash}\"}}]}}"));
        ShouldBeMalformed(() => EvidenceManifest.Decode(stored, new ManifestReceipt(Attempt, Hash(stored))), "65 relied-on");
    }

    [Fact]
    public void CanonicalDependencyOrder_SortsByTheOrdinalDForm_WhichSqlServerOrderDoesNot()
    {
        ManifestReceipt[] sqlOrder = [Dependency(SecondPredecessor), Dependency(FirstPredecessor)];
        new SqlGuid(SecondPredecessor).CompareTo(new SqlGuid(FirstPredecessor)).ShouldBeLessThan(0);

        EvidenceManifest.CanonicalDependencyOrder(sqlOrder).ShouldBe([Dependency(FirstPredecessor), Dependency(SecondPredecessor)]);
        EvidenceManifest.CanonicalDependencyOrder([]).ShouldBeEmpty();
        Should.Throw<ArgumentNullException>(() => EvidenceManifest.CanonicalDependencyOrder(null!));
        Should.Throw<ArgumentNullException>(() => EvidenceManifest.CanonicalDependencyOrder([Dependency(FirstPredecessor), null!]));
    }

    [Fact]
    public void GuidCompareTo_AgreesWithTheCanonicalOrder_SoNoListSortedByItIsRefused()
    {
        // Guid.CompareTo compares the fields unsigned in printed order, so it cannot disagree with the ordinal D form;
        // this pins that, over Guids that differ in each field and across the sign bit of each.
        Guid[] guids =
        [
            Guid.Parse("7fffffff-0000-4000-8000-000000000000"), Guid.Parse("80000000-0000-4000-8000-000000000000"),
            Guid.Parse("00000000-7fff-4000-8000-000000000000"), Guid.Parse("00000000-8000-4000-8000-000000000000"),
            Guid.Parse("00000000-0000-7fff-8000-000000000000"), Guid.Parse("00000000-0000-8000-8000-000000000000"),
            Guid.Parse("00000000-0000-4000-7f00-000000000000"), Guid.Parse("00000000-0000-4000-8000-000000000080"),
            Guid.Parse("00000000-0000-4000-8000-00000000007f"),
            .. Enumerable.Range(0, 64).Select(_ => Guid.NewGuid()),
        ];

        guids.Order().Select(g => g.ToString("D")).ShouldBe(guids.Select(g => g.ToString("D")).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void LockSets_AndSoAffectedKeys_RefuseMoreKeysThanTheCap()
    {
        PlacementLockKey[] keys = [.. Enumerable.Range(0, PlacementLockSet.MaxKeys + 1).Select(i => Key(PlacementLockClass.EvidenceHead, i))];
        ManifestMember[] members = [new ManifestMember(Genesis(0), null)];

        PlacementLockSet.Create(keys[..PlacementLockSet.MaxKeys]).Keys.Count.ShouldBe(PlacementLockSet.MaxKeys);
        Should.Throw<ArgumentException>(() => PlacementLockSet.Create(keys));
        Should.Throw<ArgumentException>(() =>
            PlacementLockSet.Create(keys[..PlacementLockSet.MaxKeys]).Union(PlacementLockSet.Create(keys[PlacementLockSet.MaxKeys..])));
        Should.Throw<ArgumentException>(() => new EvidenceManifest(Attempt, Activation, Binding, members, keys, []))
            .ParamName.ShouldBe("affectedKeys");
    }

    [Fact]
    public void ComputeUnitBinding_RefusesAUnitWithMoreChangesThanTheCap_WhenItFreezes()
    {
        EvidenceDraft change = Draft(EvidenceStream.Placement, 0);

        EvidenceManifest.ComputeUnitBinding([.. Enumerable.Repeat(change, EvidenceManifest.MaxMembers)]).Length.ShouldBe(64);
        Should.Throw<ArgumentException>(() => EvidenceManifest.ComputeUnitBinding([.. Enumerable.Repeat(change, EvidenceManifest.MaxMembers + 1)]))
            .ParamName.ShouldBe("changes");
    }

    [Fact]
    public void TheLargestLegalManifest_AndItsSeal_EncodeWithinTheirByteCaps_AndDecode()
    {
        // Every member a placement mutation on its own chain at a 19-digit sequence (the longest blob name), with a
        // predecessor another attempt wrote, so it has as many predecessor dependencies as members, plus the most
        // relied-on dependencies; and every key with a 64-character lineage. Its seal maps every member, so it is also
        // the largest legal seal.
        const long sequence = 9_000_000_000_000_000_001;
        string lineage = new('k', 64);
        ManifestMember[] members = [.. Enumerable.Range(0, EvidenceManifest.MaxMembers).Select(i => new ManifestMember(
            Receipt(Attempt, "placement", i, sequence), Receipt(AttemptOf(i + 1), "placement", i, sequence - 1)))];
        ManifestReceipt[] dependencies = EvidenceManifest.CanonicalDependencyOrder(Enumerable
            .Range(1, EvidenceManifest.MaxMembers + EvidenceManifest.MaxReliedOnDependencies)
            .Select(i => new ManifestReceipt(AttemptOf(i), KatHash)));
        PlacementLockKey[] keys = [.. Enumerable.Range(0, EvidenceManifest.MaxAffectedKeys).Select(i => Key(PlacementLockClass.EvidenceHead, i, lineage))];
        var manifest = new EvidenceManifest(Attempt, Activation, Binding, members, keys, dependencies);

        byte[] bytes = manifest.Encode();

        bytes.Length.ShouldBeLessThanOrEqualTo(EvidenceManifest.MaxManifestBytes);
        var receipt = new ManifestReceipt(Attempt, Hash(bytes));
        EvidenceManifest decoded = EvidenceManifest.Decode(bytes, receipt);
        decoded.Members.Count.ShouldBe(EvidenceManifest.MaxMembers);
        decoded.Dependencies.Count.ShouldBe(EvidenceManifest.MaxMembers + EvidenceManifest.MaxReliedOnDependencies);
        decoded.Encode().ShouldBe(bytes);
        var seal = new CommitSeal(decoded, receipt, new VersionRange(Activation, long.MaxValue - EvidenceManifest.MaxMembers, EvidenceManifest.MaxMembers));
        byte[] sealBytes = seal.Encode();
        sealBytes.Length.ShouldBeLessThanOrEqualTo(CommitSeal.MaxSealBytes);
        CommitSeal.Decode(sealBytes, decoded, receipt).ShouldBe(seal);
    }

    [Fact]
    public void ABundleOfOneThousandCreates_FitsTheCaps()
    {
        // The largest supported unit. The claim's locks are the ledger's own derivation (ClaimEvidence.ClaimLocks: the
        // ledger lock, an identity lock per exact identity and the evidence heads of its two chains, Claimed and
        // ClaimFacts), over the 1,000 identities the replay facts cap. The creates are modelled from the catalog's
        // derivation (SqlPlacementCatalog.ReserveInAsync and ClaimInAsync), which is not in Core: each create of an
        // unassigned key writes three records, its placement record and two identity records, under six locks: its
        // placement key, two identities and three evidence heads. One of each create's identities is a claimed target,
        // whose lock the claim already holds. So 3,002 members and 1 + 1,000 + 2,000 + 3,002 = 6,003 affected keys; a
        // create of an assigned key needs fewer, and even identities that did not overlap the targets would make only 7,003.
        const int creates = LedgerReplayFacts.MaxIdentities;
        HmacPlacementKeyProtector protector = LedgerFixture.Keys;
        QualifiedIdentity[] targets =
        [
            .. Enumerable.Range(0, creates).Select(i => new QualifiedIdentity(
                ShardAlias.Parse(LedgerFixture.Alias), ResourceType.Parse("Patient"), ResourceId.Parse(FormattableString.Invariant($"p{i}")))),
        ];
        PlacementLockKey[] claim = ClaimEvidence.ClaimLocks(LedgerFixture.Federation, protector, new LedgerFixture().Facts(identities: targets));
        ManifestMember[] members =
        [
            new ManifestMember(Receipt(Attempt, "ledger", 0, 1), null),
            new ManifestMember(Receipt(Attempt, "ledger", 1, 1), null),
            .. Enumerable.Range(2, 3 * creates).Select(i => new ManifestMember(Receipt(Attempt, "placement", i, 1), null)),
        ];
        PlacementLockKey[] keys =
        [
            .. claim,
            .. targets.Select(target => protector.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(target))),
            .. Enumerable.Range(0, creates).Select(i => Key(PlacementLockClass.Placement, i, protector.KeyId)),
            .. Enumerable.Range(0, creates).Select(i => Key(PlacementLockClass.Identity, i, protector.KeyId)),
            .. Enumerable.Range(0, 3 * creates).Select(i => Key(PlacementLockClass.EvidenceHead, i, protector.KeyId)),
        ];

        claim.Length.ShouldBe(1 + creates + 2);
        members.Length.ShouldBe(3002);
        PlacementLockSet affected = PlacementLockSet.Create(keys);
        affected.Keys.Count.ShouldBe(6003);
        EvidenceManifest.ComputeUnitBinding([.. Enumerable.Range(0, members.Length).Select(i => Draft(EvidenceStream.Placement, i))]).Length.ShouldBe(64);
        var manifest = new EvidenceManifest(Attempt, Activation, Binding, members, affected.Keys, []);
        byte[] bytes = manifest.Encode();
        bytes.Length.ShouldBeLessThanOrEqualTo(EvidenceManifest.MaxManifestBytes);
        EvidenceManifest.Decode(bytes, new ManifestReceipt(Attempt, Hash(bytes))).Members.Count.ShouldBe(3002);
    }

    internal static EvidenceManifest KatManifest()
    {
        EvidenceReceipt ledger = Receipt(Attempt, "ledger", new string('d', 64), 1, new string('1', 64));
        EvidenceReceipt prior = Receipt(Prior, "placement", new string('e', 64), 2, new string('2', 64));
        EvidenceReceipt third = Receipt(Attempt, "placement", new string('e', 64), 3, new string('3', 64));
        EvidenceReceipt fourth = Receipt(Attempt, "placement", new string('e', 64), 4, new string('4', 64));
        return new EvidenceManifest(
            Attempt,
            Activation,
            Binding,
            [new ManifestMember(ledger, null), new ManifestMember(third, prior), new ManifestMember(fourth, third)],
            [
                PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Ledger, new string('1', 64), Lineage),
                PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.Placement, new string('2', 64), Lineage),
                PlacementLockKey.Parse(PlacementLockKey.FormatVersion, PlacementLockClass.EvidenceHead, new string('3', 64), Lineage),
            ],
            [new ManifestReceipt(Prior, new string('5', 64))]);
    }

    private static string Hex(int value) => value.ToString("x64", CultureInfo.InvariantCulture);

    private static Guid ReliedOn(int value) => Guid.Parse(FormattableString.Invariant($"30000000-0000-4000-8000-{value:x12}"));

    private static ManifestReceipt Dependency(Guid attempt) => new(attempt, new string('5', 64));

    // One placement member on each of two chains, each continuing a chain the other predecessor attempt wrote.
    private static ManifestMember[] TwoChainMembers() =>
    [
        new ManifestMember(Receipt(Attempt, "placement", 1, 2), Receipt(FirstPredecessor, "placement", 1, 1)),
        new ManifestMember(Receipt(Attempt, "placement", 2, 2), Receipt(SecondPredecessor, "placement", 2, 1)),
    ];

    private static PlacementLockKey[] TwoChainKeys() => [Key(PlacementLockClass.EvidenceHead, 1), Key(PlacementLockClass.EvidenceHead, 2)];

    private static ManifestReceipt[] DependencyCase(string dependencyCase)
    {
        ManifestReceipt first = Dependency(FirstPredecessor), second = Dependency(SecondPredecessor);
        ManifestReceipt[] reliedOn(int count) => [.. Enumerable.Range(1, count).Select(i => Dependency(ReliedOn(i)))];
        return dependencyCase switch
        {
            "exact predecessors" => [first, second],
            "predecessors and relied-on, sorted" => EvidenceManifest.CanonicalDependencyOrder([.. reliedOn(2), second, first]),
            "64 relied-on" => [first, second, .. reliedOn(EvidenceManifest.MaxReliedOnDependencies)],
            "Guid.CompareTo order" => [.. reliedOn(2).Append(second).Append(first).OrderBy(d => d.AttemptId)],
            "65 relied-on" => [first, second, .. reliedOn(EvidenceManifest.MaxReliedOnDependencies + 1)],
            "unsorted" => [first, .. reliedOn(1), second],
            "SQL Server uniqueidentifier order" => [.. new[] { first, second }.OrderBy(d => new SqlGuid(d.AttemptId))],
            "a duplicate" => [first, second, second],
            "a self-reference" => [first, second, Dependency(Attempt)],
            "a missing predecessor" => [first],
            "a missing predecessor, replaced by a relied-on attempt" => [first, .. reliedOn(1)],
            _ => throw new ArgumentOutOfRangeException(nameof(dependencyCase), dependencyCase, null),
        };
    }

    // The two-chain manifest's canonical bytes with its dependencies array replaced, as a writer that broke the rule
    // would store it.
    private static byte[] WithDependencies(IEnumerable<ManifestReceipt> dependencies)
    {
        string valid = Encoding.UTF8.GetString(new EvidenceManifest(
            Attempt, Activation, Binding, TwoChainMembers(), TwoChainKeys(), [Dependency(FirstPredecessor), Dependency(SecondPredecessor)]).Encode());
        string prefix = valid[..(valid.IndexOf("\"dependencies\":[", StringComparison.Ordinal) + "\"dependencies\":[".Length)];
        return Encoding.UTF8.GetBytes(prefix + string.Join(',', dependencies.Select(d =>
            FormattableString.Invariant($"{{\"attemptId\":\"{d.AttemptId:D}\",\"contentHash\":\"{d.ContentHash}\"}}"))) + "]}");
    }

    private static Guid AttemptOf(int value) => new(value, 0, 0, [0x40, 0, 0, 0, 0, 0, 0, 0]);

    private static EvidenceReceipt Genesis(int chain) => Receipt(Attempt, "ledger", chain, 1);

    private static EvidenceReceipt Receipt(Guid attempt, string stream, int chain, long sequence) =>
        Receipt(attempt, stream, Hex(chain), sequence, KatHash);

    private static EvidenceReceipt Receipt(Guid attempt, string stream, string chain, long sequence, string hash) =>
        new(FormattableString.Invariant($"attempts/{attempt:D}/{stream}/{chain}/{sequence:D10}.json"), hash);

    private static PlacementLockKey Key(PlacementLockClass lockClass, int value, string lineage = Lineage) =>
        PlacementLockKey.Parse(PlacementLockKey.FormatVersion, lockClass, Hex(value), lineage);

    private static EvidenceDraft Draft(EvidenceStream stream, int key) =>
        new(stream, Hex(key), EvidenceTransitions.Assigned, new Target(ShardAlias.Parse("k7q2"), 1, 1), Activation, 1,
            DateTimeOffset.UnixEpoch, new Dictionary<string, string>());
}
