using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Ignixa.Federation.Tests.Integration.Search.NativePrototypeHost;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The certified reference paths, <c>_revinclude=Observation:subject</c> and the distributed forward chain
/// <c>Observation?subject:Patient.name=Orchid</c>, and the token OR lists, <c>_include</c> and distributed <c>_has</c> they
/// enable, run by the stock catalog <c>Program</c> over two real native shards loaded
/// by <c>deploy/prototype/shards/start.py</c> with the collision corpus and the reference supplement, composed by
/// <see cref="NativePrototypeHost"/>. The test is opt-in: it is skipped unless <c>FED_NATIVE_EAST_BASE</c> and
/// <c>FED_NATIVE_WEST_BASE</c> are set, so no native behaviour is claimed. When <c>FED_NATIVE_RECEIPTS</c> names a directory,
/// the admission log, the host's <c>/metadata</c>, every gateway page and a per-page list of (mode, fullUrl) are written there.
/// </summary>
/// <remarks>
/// The procedure is <see cref="ReferencePathRun"/>: admission must certify the reference paths on the native owners, and a
/// Patient view, token narrowing ("without token OR lists, _include or _has") or a refusal fails the test with the catalog's own logged reason. <see cref="CommittedReferenceSeedTests"/>
/// runs the same procedure offline against scripted owners loaded with the same committed seeds.
/// </remarks>
public sealed class NativePrototypeReferencePathTests
{
    [Fact]
    public async Task TheReferencePaths_AreCertifiedOnTwoNativeOwners_AndServeOwnerQualifiedEntries()
    {
        (string eastBase, string westBase) = RequireBases();
        string? receipts = Receipts();
        using var contentRoot = new ContentRoot(receipts);
        using var logs = new CapturedLogs();
        using SearchHost host = Start(contentRoot.Path, eastBase, westBase, services => services.AddSingleton<ILoggerProvider>(logs));

        await ReferencePathRun.RunAsync(host, logs, eastBase, westBase, receipts, TestContext.Current.CancellationToken);
    }
}