using System.Reflection;
using System.Runtime.CompilerServices;
using Ignixa.Federation.Evidence.Blob;
using Shouldly;

namespace Ignixa.Federation.Tests.EvidenceBlob;

/// <summary>
/// Addendum 11, T2, on the built writer assembly: it exports nothing a host could register, and only this project sees
/// its internals. Core's <c>EvidenceBlobIsolationTests</c> check the same from the source tree, without Docker.
/// </summary>
public sealed class BlobEvidenceWriterAssemblyTests
{
    private static readonly Assembly Writer = typeof(BlobEvidenceWriter).Assembly;

    [Fact]
    public void TheWriterAssembly_ExportsNoType() => Writer.GetExportedTypes().ShouldBeEmpty();

    [Fact]
    public void TheWriterAssembly_BefriendsOnlyThisTestProject() =>
        Writer.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(friend => friend.AssemblyName)
            .ShouldBe(["Ignixa.Federation.Tests.EvidenceBlob"]);
}
