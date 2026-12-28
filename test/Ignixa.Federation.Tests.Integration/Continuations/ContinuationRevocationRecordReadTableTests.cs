using System.Net;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Continuations.KeyRingRig;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// One bad file in the revocation record, whatever its name and content, never makes the record forget a revocation that
/// file or another names (#134): the read goes through every file, keeps every subject acceptable on its own (from the
/// name, as an entry; from content naming something else, as doubtful) and drops only a revoke-all dated beyond the clock.
/// Once the bad file is removed and the record reads clean, every such subject is still refused, a name's is written back,
/// and a doubtful one is never recorded nor revoked on the share.
/// </summary>
public sealed class ContinuationRevocationRecordReadTableTests(RecordReadTemplate template) : IClassFixture<RecordReadTemplate>
{
    public static TheoryData<string, string, string> Rows()
    {
        var data = new TheoryData<string, string, string>();
        string[] names = ["key", "date", "beyond-skew", "unreadable"];
        foreach (string name in names)
        {
            foreach (string content in new[] { "matches", "other-key", "other-date", "beyond-skew", "unparseable", "unreadable" })
            {
                data.Add("file", name, content);
            }
        }

        // A link, a directory or a link to a directory is never followed, so its content is never read: one row per name.
        foreach (string name in names)
        {
            data.Add("link", name, "not-read");
            data.Add("directory", name, "not-read");
            data.Add("directory-link", name, "not-read");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task BadFile_NeverMakesTheRecordForgetARevocation(string kind, string name, string content)
    {
        RecordReadTemplate t = template;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset beyond = now + TimeSpan.FromDays(1);
        string fileName = name switch
        {
            "key" => RevocationEntry.ForKey(t.Kn, now).FileName,
            "date" => RevocationEntry.ForBefore(t.D1, now).FileName,
            "beyond-skew" => RevocationEntry.ForBefore(beyond, now).FileName,
            _ => $"revoked-{t.Kn:N}.jsn",
        };
        byte[] bytes = content switch
        {
            "matches" => name switch
            {
                "date" => RevocationEntry.ForBefore(t.D1, now).Content.ToArray(),
                "beyond-skew" => RevocationEntry.ForBefore(beyond, now).Content.ToArray(),
                _ => RevocationEntry.ForKey(t.Kn, now).Content.ToArray(),
            },
            "other-key" or "unreadable" or "not-read" => RevocationEntry.ForKey(t.Kc, now).Content.ToArray(),
            "other-date" => RevocationEntry.ForBefore(t.D2, now).Content.ToArray(),
            "beyond-skew" => RevocationEntry.ForBefore(now + TimeSpan.FromDays(2), now).Content.ToArray(),
            _ => "not json"u8.ToArray(),
        };

        // What the rules say each row leaves refused: the good entry; what an acceptable name says (an entry); what content
        // naming something else says (doubtful), unless it is a revoke-all beyond the clock, or can't be read.
        Guid[] fromName = name switch { "key" => [t.Kn], "date" => [t.A], _ => [] };
        bool contentRead = kind == "file" && content is not ("unparseable" or "unreadable");
        Guid[] fromContent = !contentRead ? [] : content switch
        {
            "matches" when name == "unreadable" => [t.Kn],
            "other-key" => [t.Kc],
            "other-date" => [t.A, t.B],
            _ => [],
        };
        string[] doubtfulFiles = !contentRead ? [] : content switch
        {
            "matches" when name == "unreadable" => [RevocationEntry.ForKey(t.Kn, now).FileName],
            "other-key" => [RevocationEntry.ForKey(t.Kc, now).FileName],
            "other-date" => [RevocationEntry.ForBefore(t.D2, now).FileName],
            _ => [],
        };
        RevocationRecordStatus status = name is "beyond-skew" or "unreadable" || (contentRead && content == "beyond-skew")
            ? RevocationRecordStatus.Invalid
            : kind != "file" ? RevocationRecordStatus.Unavailable : RevocationRecordStatus.Read;
        bool damaged = kind == "file" && status == RevocationRecordStatus.Read && content != "matches";
        HashSet<Guid> refused = [t.G, .. fromName, .. fromContent];

        using var ring = new RingDirectory();
        foreach ((string file, byte[] key) in t.KeyFiles)
        {
            ring.WriteOwnerOnly(file, key);
        }

        WriteEntry(ring.Record, RevocationEntry.ForKey(t.G, now));
        using SearchHost replica = Replica(ring, timing: Fast);
        ContinuationKeyGate gate = replica.Services.GetRequiredService<ContinuationKeyGate>();
        await UntilAsync(async () => await RefusedAsync(replica, t.Links[t.G]), "the good entry is refused");

        string path = Path.Combine(ring.Record.Path, fileName);
        using var elsewhere = new RecordDirectory(provisioned: false);
        UnreadableFile? unreadable = null;
        if (kind is "link" or "directory-link")
        {
            string target = Path.Combine(elsewhere.Path, fileName);
            if (kind == "link")
            {
                SharedFiles.WriteAllBytes(target, bytes);
            }
            else
            {
                Directory.CreateDirectory(target);
                SharedFiles.WriteAllBytes(Path.Combine(target, RevocationEntry.ForKey(t.Kc, now).FileName), bytes);
            }

            try
            {
                _ = kind == "link" ? File.CreateSymbolicLink(path, target) : Directory.CreateSymbolicLink(path, target);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Assert.Skip($"Creating a symbolic link needs a privilege this host lacks ({ex.GetType().Name}).");
            }
        }
        else if (kind == "directory")
        {
            Directory.CreateDirectory(path);
            SharedFiles.WriteAllBytes(Path.Combine(path, RevocationEntry.ForKey(t.Kc, now).FileName), bytes);
        }
        else if (content == "unreadable")
        {
            // Unreadable from the moment it has its name: a check landing in between would read it and rightly refuse Kc for
            // good, which this row says it never learns.
            unreadable = WriteUnreadable(path, bytes);
        }
        else
        {
            SharedFiles.WriteAllBytes(path, bytes);
        }

        try
        {
            // The read itself: the status, and every acceptable subject, whatever else the record holds.
            RevocationRecordReading reading = new ContinuationRevocationRecord(new DirectoryInfo(ring.Record.Path)).Read(new RevocationRecordSink());
            reading.Status.ShouldBe(status);
            if (kind != "file")
            {
                reading.Problem.ShouldNotBeNull().ShouldContain(fileName);
            }
            reading.Entries.Select(e => e.FileName).ShouldContain(RevocationEntry.ForKey(t.G, now).FileName);
            reading.Entries.Where(e => e.FileName != RevocationEntry.ForKey(t.G, now).FileName).Select(e => e.FileName)
                .ShouldBe(fromName.Length > 0 ? [fileName] : []);
            reading.Doubtful.Select(e => e.FileName).ShouldBe(doubtfulFiles, ignoreOrder: true);
            reading.Entries.Concat(reading.Doubtful).ShouldAllBe(e => e.Before == null || e.Before <= DateTimeOffset.UtcNow + ContinuationKeyRing.MaxClockSkew);

            // The replica: refuses each subject while the file is there, and reports the row's status.
            foreach (Guid key in refused)
            {
                await UntilAsync(async () => await RefusedAsync(replica, t.Links[key]), $"key {t.Label(key)} is refused while the file is there");
            }

            await UntilAsync(
                () => Task.FromResult(gate.State.Record.Status == status && (gate.State.Record.Damaged is not null) == damaged),
                $"the replica reports {status}{(damaged ? ", damaged" : string.Empty)}");
        }
        finally
        {
            if (unreadable is not null)
            {
                // The name goes first, while the file is still unreadable: a check landing before the delete must not read Kc.
                unreadable.Remove();
            }
            else if (kind is "directory" or "directory-link")
            {
                // A link to a directory is removed as a link; its target is left alone.
                Directory.Delete(path, recursive: kind == "directory");
            }
            else
            {
                SharedFiles.Delete(path);
            }
        }

        // A clean check: every subject still refused, a name's written back, a doubtful one never recorded nor revoked on the
        // share; nothing else refused.
        string[] writtenBack = fromName.Length > 0 ? [fileName] : [];
        await UntilAsync(
            () => Task.FromResult(gate.State.Record is { Status: RevocationRecordStatus.Read, Damaged: null } && writtenBack.All(f => File.Exists(Path.Combine(ring.Record.Path, f)))),
            "the record reads clean and a name's subject is written back");
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
        foreach (Guid key in t.AllKeys)
        {
            (await replica.FollowAsync(t.Links[key])).StatusCode.ShouldBe(
                refused.Contains(key) ? HttpStatusCode.BadRequest : HttpStatusCode.OK, $"key {t.Label(key)} after the file is removed");
        }

        foreach (string file in doubtfulFiles)
        {
            File.Exists(Path.Combine(ring.Record.Path, file)).ShouldBeFalse($"{file} is never recorded on the strength of a damaged file");
        }

        foreach (Guid key in fromContent.Except(fromName))
        {
            ring.IsRevokedOnTheShare(key).ShouldBeFalse($"key {t.Label(key)} is never revoked on the share on the strength of a damaged file");
        }
    }

    private static void WriteEntry(RecordDirectory record, RevocationEntry entry) =>
        SharedFiles.WriteAllBytes(Path.Combine(record.Path, entry.FileName), entry.Content.ToArray());

    private static async Task<bool> RefusedAsync(SearchHost replica, string link) =>
        (await replica.FollowAsync(link)).StatusCode == HttpStatusCode.BadRequest;

    private static async Task UntilAsync(Func<Task<bool>> condition, string what, int seconds = 30)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(seconds));
        while (!await condition())
        {
            guard.IsCancellationRequested.ShouldBeFalse($"timed out waiting until {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>
/// A ring with six keys, created in order (A, B, Kn, Kc, G, then C, the one served), and a link issued under each; each
/// row copies its key files, so links issued here redeem on the row's replica. D1 revokes A only; D2, A and B.
/// </summary>
public sealed class RecordReadTemplate : IAsyncLifetime
{
    private readonly RingDirectory _ring = new();

    internal Guid A { get; private set; }

    internal Guid B { get; private set; }

    internal Guid Kn { get; private set; }

    internal Guid Kc { get; private set; }

    internal Guid G { get; private set; }

    internal Guid C { get; private set; }

    internal DateTimeOffset D1 { get; private set; }

    internal DateTimeOffset D2 { get; private set; }

    internal Dictionary<Guid, string> Links { get; } = [];

    internal (string File, byte[] Content)[] KeyFiles { get; private set; } = [];

    internal Guid[] AllKeys => [A, B, Kn, Kc, G, C];

    internal string Label(Guid key) =>
        key == A ? "A" : key == B ? "B" : key == Kn ? "Kn" : key == Kc ? "Kc" : key == G ? "G" : key == C ? "C" : key.ToString();

    public async ValueTask InitializeAsync()
    {
        using (SearchHost replica = Replica(_ring, timing: Fast))
        {
            A = Guid.Parse(Path.GetFileNameWithoutExtension(_ring.KeyFiles.Single())["key-".Length..]);
            Links[A] = await FirstNextAsync(replica);
            Guid[] next = new Guid[5];
            for (int i = 0; i < next.Length; i++)
            {
                next[i] = _ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
                Links[next[i]] = await IssuedUnderAsync(replica, next[i]);
            }

            (B, Kn, Kc, G, C) = (next[0], next[1], next[2], next[3], next[4]);
        }

        using (Microsoft.Extensions.DependencyInjection.ServiceProvider reader = _ring.Writer())
        {
            IReadOnlyCollection<IKey> keys = reader.GetRequiredService<IKeyManager>().GetAllKeys();
            D1 = keys.Single(k => k.KeyId == A).CreationDate.AddTicks(1);
            D2 = keys.Single(k => k.KeyId == B).CreationDate.AddTicks(1);
            keys.Count(k => k.CreationDate < D1).ShouldBe(1);
            keys.Count(k => k.CreationDate < D2).ShouldBe(2);
        }

        KeyFiles = [.. _ring.KeyFiles.Select(f => (Path.GetFileName(f), File.ReadAllBytes(f)))];
    }

    // Issues first pages until one is protected under the key. A 503 transient is retried: a check whose ring read predates a
    // key Data Protection has already loaded finds that key missing from its read and closes the gate until the next check.
    private static async Task<string> IssuedUnderAsync(SearchHost host, Guid key)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            SearchResult first = await host.GetAsync(PagedQuery);
            if (first.StatusCode == HttpStatusCode.OK && KeyIdOf(first.Link("next").ShouldNotBeNull()) is var issued && issued == key)
            {
                return first.Link("next")!;
            }

            first.StatusCode.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
            await Task.Delay(100, guard.Token);
        }
    }

    public ValueTask DisposeAsync()
    {
        _ring.Dispose();
        return ValueTask.CompletedTask;
    }
}
