using System.Net;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Continuations.KeyRingRig;
using static Ignixa.Federation.Tests.Integration.Drills.DrillChecks;

namespace Ignixa.Federation.Tests.Integration.Continuations;

/// <summary>
/// The revocation record (design §7.4.1, #134): a directory outside the key ring, and out of its backups, that keeps a key
/// revoked on every replica after the ring is restored from a backup taken before the revocation.
/// </summary>
public sealed class ContinuationKeyRingRevocationRecordTests
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // Astra's first criterion, and the restore path end to end: two running replicas, a revocation they record, then the
    // ring's key files put back from a copy taken before it.
    [Fact]
    public async Task RingRestoredFromABackupThatPredatesARevocation_KeepsTheKeyRefusedOnEveryReplica_AndRevokesItOnTheShareAgain()
    {
        using var ring = new RingDirectory();
        using var backup = new RingDirectory(provisioned: false);
        using SearchHost first = Replica(ring, timing: Fast);
        using SearchHost second = Replica(ring, timing: Fast);
        Guid revoked = KeyOf(ring.KeyFiles.Single());
        string underRevoked = await FirstNextAsync(first);
        Guid replacement = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(first, replacement);
        await IssuedUnderAsync(second, replacement);
        CopyKeys(ring.Path, backup.Path);

        ring.Revoke(revoked);
        await UntilExistsAsync(ring.Record.EntryFor(revoked));
        await UntilAsync(async () => await RefusedAsync(first, underRevoked) && await RefusedAsync(second, underRevoked), "both replicas refuse the revoked key");

        // The restore: the ring's own files go back to the backup, which holds the key unrevoked.
        RestoreKeys(backup.Path, ring.Path);

        // Refused throughout, from the set each replica already holds, until and after the share is revoked again.
        await UntilAsync(
            async () =>
            {
                (await first.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                (await second.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                return ring.IsRevokedOnTheShare(revoked);
            },
            "a replica revokes the recorded key on the share again");
        for (int check = 0; check < 5; check++)
        {
            (await first.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await second.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        // Astra's third criterion: keys that weren't revoked still redeem after reconciliation.
        await ShouldRedeemEachOthersLinksAsync([first, second]);
        await HealthyAfterACheckAsync(first);
        await HealthyAfterACheckAsync(second);
    }

    // Restart and restore are one path: a replica that starts on a ring restored from before a recorded revocation refuses
    // the key from its first check, and becomes ready only once it has read the record.
    [Fact]
    public async Task FreshReplicaOnARestoredRing_RefusesTheRecordedKeyFromItsFirstCheck_AndRedeemsTheOthers()
    {
        using var ring = new RingDirectory();
        string underRevoked;
        Guid revoked;
        using (SearchHost seed = Replica(ring, timing: Fast))
        {
            revoked = KeyOf(ring.KeyFiles.Single());
            underRevoked = await FirstNextAsync(seed);
        }

        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromHours(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
        WriteEntry(ring.Record, RevocationEntry.ForKey(revoked, DateTimeOffset.UtcNow));

        using SearchHost replica = Replica(ring, timing: Fast);
        (await replica.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await UntilAsync(() => Task.FromResult(ring.IsRevokedOnTheShare(revoked)), "the replica revokes the recorded key on the share");
        (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // Astra's second criterion. An entry is known by its name, so a record is incomplete when a file that looks like an
    // entry has a name that can't be read: whatever it revokes is unknown.
    [Theory]
    [InlineData("missing-marker")]
    [InlineData("unparseable-key-name")]
    [InlineData("unparseable-date-name")]
    public async Task Readiness_StaysBlocked_WhileTheRecordIsMissingOrIncomplete(string fault)
    {
        using var ring = new RingDirectory();
        string bad = Path.Combine(ring.Record.Path, fault == "unparseable-date-name" ? "revoked-before-soon.json" : "revoked-not-a-key-id.json");
        switch (fault)
        {
            case "missing-marker":
                SharedFiles.Delete(ring.Record.MarkerPath);
                break;
            case "unparseable-key-name":
                SharedFiles.WriteAllBytes(bad, RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow).Content.ToArray());
                break;
            default:
                SharedFiles.WriteAllText(bad, "{\"v\":1,\"before\":");
                break;
        }

        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast);
        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Description?.Contains("revocation record", StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldNotContain(ring.Record.Path);
        (await replica.GetAsync(PagedQuery)).StatusCode.ShouldNotBe(HttpStatusCode.OK);

        // Still blocked a few retries later: nothing but the record coming back makes it ready.
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);

        if (fault == "missing-marker")
        {
            SharedFiles.WriteAllText(ring.Record.MarkerPath, "provisioned");
        }
        else
        {
            SharedFiles.Delete(bad);
        }

        await replica.WaitForReadinessAsync();
        (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy)).Status.ShouldBe(HealthStatus.Healthy);
        (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("revoked-not-a-key-id.json")]
    [InlineData("revoked-before-soon.json")]
    [InlineData("revoked-0123456789abcdef0123456789abcde.json")]
    public async Task EntryWhoseNameCantBeRead_ClosesTheGateOnARunningReplica_UntilItIsFixed(string name)
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        string issued = await FirstNextAsync(replica);

        string bad = Path.Combine(ring.Record.Path, name);
        SharedFiles.WriteAllBytes(bad, RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow).Content.ToArray());

        (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy)).Description.ShouldNotBeNull().ShouldContain("revocation record");

        // The gate is closed but the key isn't revoked: the link is still good, so the caller is told to retry, not to
        // discard it; and no link is issued meanwhile.
        ShouldBeOutcome(await replica.FollowAsync(issued), HttpStatusCode.ServiceUnavailable, "transient");
        ShouldBeOutcome(await replica.GetAsync(PagedQuery), HttpStatusCode.ServiceUnavailable, "transient");

        SharedFiles.Delete(bad);
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
        (await replica.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RecordThatCantBeWritten_IsDegraded_RefusesTheKeyMeanwhile_AndRecordsItOnceWritable()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid revoked = KeyOf(ring.KeyFiles.Single());
        string underRevoked = await FirstNextAsync(replica);
        Guid replacement = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underReplacement = await IssuedUnderAsync(replica, replacement);

        ring.Record.MakeReadOnly();
        try
        {
            ring.Revoke(revoked);
            HealthCheckResult health = await WaitForHealthAsync(
                replica, h => h.Description?.Contains("RevocationsPath) can't be written", StringComparison.Ordinal) == true);
            health.Status.ShouldBe(HealthStatus.Degraded);
            (await replica.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await replica.FollowAsync(underReplacement)).StatusCode.ShouldBe(HttpStatusCode.OK);
            File.Exists(ring.Record.EntryFor(revoked)).ShouldBeFalse();
        }
        finally
        {
            ring.Record.Restore();
        }

        await UntilExistsAsync(ring.Record.EntryFor(revoked));
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
        (await replica.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task EntryDeletedFromTheRecord_IsWrittenBackByARunningReplica()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid revoked = KeyOf(ring.KeyFiles.Single());
        string underRevoked = await FirstNextAsync(replica);
        ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
        ring.Revoke(revoked);
        string entry = ring.Record.EntryFor(revoked);
        await UntilExistsAsync(entry);
        byte[] recorded = await File.ReadAllBytesAsync(entry, TestContext.Current.CancellationToken);

        SharedFiles.Delete(entry);

        await UntilExistsAsync(entry);
        (await File.ReadAllBytesAsync(entry, TestContext.Current.CancellationToken)).ShouldBe(recorded);
        (await replica.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task CurrentKeyRevokedByTheRecord_GetsASuccessorUnderTheLock_AndItsLinksAreRefused()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid current = KeyOf(ring.KeyFiles.Single());
        string underCurrent = await FirstNextAsync(replica);

        WriteEntry(ring.Record, RevocationEntry.ForKey(current, DateTimeOffset.UtcNow));

        await UntilAsync(() => Task.FromResult(ring.KeyFiles.Length == 2 && ring.IsRevokedOnTheShare(current)), "a successor is created and the key revoked on the share");

        // Until the provider loads the successor no link is issued at all: never one under the revoked key.
        (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy)).Status.ShouldBe(HealthStatus.Healthy);
        Guid successor = ring.KeyFiles.Select(KeyOf).Single(k => k != current);
        string underSuccessor = await IssuedUnderAsync(replica, successor);
        (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await replica.FollowAsync(underSuccessor)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("lock-held-by-a-peer")]
    [InlineData("key-writes-fail")]
    public async Task CurrentKeyRevokedByTheRecord_WithoutASuccessor_IsNotReady_AndRefusesEveryLink(string obstacle)
    {
        using var ring = new RingDirectory();
        bool shareFull = false;
        using var open = new ManualResetEventSlim(initialState: true);
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, () => Volatile.Read(ref shareFull)));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        Guid current = KeyOf(ring.KeyFiles.Single());
        string underCurrent = await FirstNextAsync(replica);
        await using (FileStream? peer = obstacle == "lock-held-by-a-peer" ? ring.HoldLock() : null)
        {
            Volatile.Write(ref shareFull, obstacle == "key-writes-fail");
            WriteEntry(ring.Record, RevocationEntry.ForKey(current, DateTimeOffset.UtcNow));

            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);
            CloseRefreshWindow(replica);

            // A link under the revoked key is refused for good; no new link can be issued yet, which is retryable.
            (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            ShouldBeOutcome(await replica.GetAsync(PagedQuery), HttpStatusCode.ServiceUnavailable, "transient");
            ring.KeyFiles.Length.ShouldBe(1);
        }

        Volatile.Write(ref shareFull, false);

        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy, seconds: 180);
        ring.KeyFiles.Length.ShouldBe(2);
        (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReadOnlyRing_RefusesARecordedKeyLocally_WithoutRevokingItOnTheShare()
    {
        using var ring = new RingDirectory();
        string underRecorded;
        Guid recorded;
        using (SearchHost seed = Replica(ring, timing: Fast))
        {
            recorded = KeyOf(ring.KeyFiles.Single());
            underRecorded = await FirstNextAsync(seed);
        }

        // The later key is Data Protection's default: a read-only ring can't revoke the recorded one, so the framework must
        // not be serving it (if it were, the replica would be Unhealthy, as it couldn't write a successor either).
        Guid other = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        WriteEntry(ring.Record, RevocationEntry.ForKey(recorded, DateTimeOffset.UtcNow));
        ring.MakeReadOnly();
        try
        {
            using SearchHost replica = Replica(ring, timing: Fast);
            HealthCheckResult health = await WaitForCheckedHealthAsync(replica);
            health.Status.ShouldBe(HealthStatus.Degraded);
            health.Description.ShouldNotBeNull().ShouldContain("read-only");
            (await replica.FollowAsync(underRecorded)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            string fresh = await IssuedUnderAsync(replica, other);
            (await replica.FollowAsync(fresh)).StatusCode.ShouldBe(HttpStatusCode.OK);
            ring.IsRevokedOnTheShare(recorded).ShouldBeFalse();
        }
        finally
        {
            ring.Restore();
        }
    }

    [Fact]
    public async Task RecordOnTheRingsShare_StartsWithAWarning()
    {
        using var ring = new RingDirectory();
        using var warnings = new LogCapture();
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: services => services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(warnings));

        // Both temporary directories sit on one mount here, as a record on the ring's own share would.
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        warnings.Messages.ShouldContain(m => m.Contains("same share as the key ring", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SharedRingWithoutARecord_IsDegraded_WithAWarning()
    {
        using var ring = new RingDirectory();
        using var warnings = new LogCapture();
        using SearchHost replica = SearchHost.Start(setup =>
        {
            Shared(setup, ring);
            setup.Settings.Remove($"{ContinuationKeyRingSettings.SectionName}:RevocationsPath");
            setup.ConfigureServices = services =>
            {
                services.AddSingleton(Fast);
                services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(warnings);
            };
        });

        HealthCheckResult health = await WaitForCheckedHealthAsync(replica);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description.ShouldNotBeNull().ShouldContain("RevocationsPath");
        warnings.Messages.ShouldContain(m => m.Contains("No revocation record is configured", StringComparison.Ordinal));
        (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("the-ring")]
    [InlineData("inside-the-ring")]
    public void RecordInsideTheRing_RefusesStartup(string where)
    {
        using var ring = new RingDirectory();
        string record = where == "the-ring" ? ring.Path : Directory.CreateDirectory(Path.Combine(ring.Path, "revocations")).FullName;
        SharedFiles.WriteAllText(Path.Combine(record, ContinuationRevocationRecord.MarkerFileName), "record");

        Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
        {
            Shared(setup, ring);
            setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:RevocationsPath"] = record;
        })).Message.ShouldContain("RevocationsPath must not be the ring directory");
    }

    // Placement is judged by the marker's id, not by paths: the record reached through a link (a junction on Windows,
    // which needs no privilege) that leads into the ring is found there, wherever the configured path seems to point.
    [Fact]
    public void RecordReachingTheRingThroughALinkOrJunction_RefusesStartup()
    {
        using var ring = new RingDirectory();
        DirectoryInfo elsewhere = Directory.CreateTempSubdirectory("ignixa-linked-record-");
        try
        {
            string inside = Directory.CreateDirectory(Path.Combine(ring.Path, "revocations")).FullName;
            SharedFiles.WriteAllText(Path.Combine(inside, ContinuationRevocationRecord.MarkerFileName), Guid.NewGuid().ToString());
            string link = Path.Combine(elsewhere.FullName, "record");
            CreateDirectoryLink(link, inside);

            Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
            {
                Shared(setup, ring);
                setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:RevocationsPath"] = link;
            })).Message.ShouldContain("RevocationsPath must not be the ring directory");
        }
        finally
        {
            elsewhere.Delete(recursive: true);
        }
    }

    [Fact]
    public void RecordInsideTheRingSpelledInAnotherCase_RefusesStartup_OnWindows()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Windows paths are case-insensitive.");
        using var ring = new RingDirectory();
        string inside = Directory.CreateDirectory(Path.Combine(ring.Path, "revocations")).FullName;
        SharedFiles.WriteAllText(Path.Combine(inside, ContinuationRevocationRecord.MarkerFileName), Guid.NewGuid().ToString());

        Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
        {
            Shared(setup, ring);
            setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:RevocationsPath"] = inside.ToUpperInvariant();
        })).Message.ShouldContain("RevocationsPath must not be the ring directory");
    }
    [Fact]
    public async Task RecordReachedThroughALinkedDirectory_IsUsedWhereItReallyIs_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Symbolic links need no privilege on Linux only.");
        using var ring = new RingDirectory();
        DirectoryInfo parent = Directory.CreateTempSubdirectory("ignixa-linked-record-");
        try
        {
            string link = Path.Combine(parent.FullName, "record");
            Directory.CreateSymbolicLink(link, ring.Record.Path);
            using SearchHost replica = SearchHost.Start(setup =>
            {
                Shared(setup, ring);
                setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:RevocationsPath"] = link;
                setup.ConfigureServices = services => services.AddSingleton(Fast);
            });

            Guid revoked = KeyOf(ring.KeyFiles.Single());
            ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
            ring.Revoke(revoked);
            await UntilExistsAsync(ring.Record.EntryFor(revoked));
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(ring.Record.EntryFor(revoked)).ShouldBe(OwnerOnly);
            }
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task EntryThatIsASymbolicLink_KeepsAFreshReplicaNotReady_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unprivileged symbolic links apply on Linux only.");
        using var ring = new RingDirectory();
        using var elsewhere = new RecordDirectory(provisioned: false);
        RevocationEntry entry = RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow);
        string path = Path.Combine(ring.Record.Path, entry.FileName);
        string target = Path.Combine(elsewhere.Path, entry.FileName);
        SharedFiles.WriteAllBytes(target, entry.Content.ToArray());
        File.CreateSymbolicLink(path, target);

        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast);
        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Description?.Contains("revocation record entry", StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain("symbolic link");

        SharedFiles.Delete(path);
        await replica.WaitForReadinessAsync();
    }

    // Entries hold only key ids and dates. On an SMB mount the mount fixes every file's mode (often 0777) and chmod does
    // nothing, so refusing a readable entry would keep every restarting replica out of readiness for good.
    [Fact]
    public async Task EntryReadableByOthers_IsAccepted_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        string underRecorded;
        Guid recorded;
        using (SearchHost seed = Replica(ring, timing: Fast))
        {
            recorded = KeyOf(ring.KeyFiles.Single());
            underRecorded = await FirstNextAsync(seed);
        }

        ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
        WriteEntry(ring.Record, RevocationEntry.ForKey(recorded, DateTimeOffset.UtcNow));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ring.Record.EntryFor(recorded), OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        (await replica.FollowAsync(underRecorded)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // Whoever can write the record can remove a revocation before a restart: warned, never refused or degraded.
    [Fact]
    public async Task RecordWritableByOthers_StartsWithOneWarning_AndStaysHealthy_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var ring = new RingDirectory();
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ring.Record.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        }

        using var warnings = new LogCapture();
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: services => services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(warnings));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        warnings.Messages.Count(m => m.Contains("can be written by users other than", StringComparison.Ordinal)).ShouldBe(1);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
    }
    [Fact]
    public void OwnEntries_AreOwnerOnlyWhateverTheUmask_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes apply on Linux only.");
        using var directory = new RecordDirectory();
        var record = new ContinuationRevocationRecord(new DirectoryInfo(directory.Path));
        RevocationEntry entry = RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow);
        record.Write(entry);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.Combine(directory.Path, entry.FileName)).ShouldBe(OwnerOnly);
        }
    }

    // A revoke-all revokes keys created strictly before its date, the comparison Data Protection itself makes: shown first
    // against Data Protection, then against a replica reading the same date from the record.
    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task RevokeAllEntry_RevokesKeysCreatedBeforeItsDate_AsDataProtectionDoes(long ticksAfterCreation, bool revoked)
    {
        using var ring = new RingDirectory();
        string underFirst;
        IKey first;
        using (SearchHost seed = Replica(ring, timing: Fast))
        {
            underFirst = await FirstNextAsync(seed);
            using ServiceProvider reader = ring.Writer();
            first = reader.GetRequiredService<IKeyManager>().GetAllKeys().Single();
        }

        DateTimeOffset date = first.CreationDate.AddTicks(ticksAfterCreation);
        using (var dataProtection = new RingDirectory())
        {
            SharedFiles.Copy(ring.KeyFiles.Single(), Path.Combine(dataProtection.Path, Path.GetFileName(ring.KeyFiles.Single())));
            using (ServiceProvider writer = dataProtection.Writer())
            {
                writer.GetRequiredService<IKeyManager>().RevokeAllKeys(date, "test");
            }

            dataProtection.IsRevokedOnTheShare(first.KeyId).ShouldBe(revoked, "Data Protection's own rule");
        }

        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromHours(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
        WriteEntry(ring.Record, RevocationEntry.ForBefore(date, DateTimeOffset.UtcNow));
        using SearchHost replica = Replica(ring, timing: Fast);

        (await replica.FollowAsync(underFirst)).StatusCode.ShouldBe(revoked ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        if (revoked)
        {
            await UntilAsync(() => Task.FromResult(ring.IsRevokedOnTheShare(first.KeyId)), "the replica revokes the covered key on the share");
        }
        else
        {
            ring.IsRevokedOnTheShare(first.KeyId).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task RevokeAllOnTheShare_IsRecordedAsARevokeAll()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        string issued = await FirstNextAsync(replica);

        // A whole second after the key was created, and not in the future, so the key it revokes is the only one.
        await Task.Delay(TimeSpan.FromSeconds(1.1), TestContext.Current.CancellationToken);
        DateTimeOffset date = new(DateTimeOffset.UtcNow.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeAllKeys(date, "test");
        }

        await UntilExistsAsync(Path.Combine(ring.Record.Path, $"revoked-before-{date.UtcTicks}.json"));
        (await replica.FollowAsync(issued)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
    }

    // The coordinator's amendment: once reconciled, a record outage is Degraded with the gate open; the revoked set only
    // grows, and revocations still arrive through the ring and are recorded when the record returns.
    [Theory]
    [InlineData("marker-hidden")]
    [InlineData("directory-denied")]
    public async Task RecordOutageOnAReconciledReplica_IsDegraded_RevokedKeysStayRefused_AndOthersRedeem(string outage)
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid earlier = KeyOf(ring.KeyFiles.Single());
        string underEarlier = await FirstNextAsync(replica);
        Guid later = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underLater = await IssuedUnderAsync(replica, later);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);
        ring.Revoke(earlier);
        await UntilExistsAsync(ring.Record.EntryFor(earlier));

        Action end = Outage(ring.Record, outage);
        try
        {
            HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
            health.Description.ShouldNotBeNull().ShouldContain("revocation record");
            (await replica.FollowAsync(underEarlier)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await replica.FollowAsync(underLater)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);

            // A revocation made during the outage still reaches the replica through the ring.
            ring.Revoke(later);
            await UntilAsync(async () => await RefusedAsync(replica, underLater), "the revocation made during the outage is refused");
            (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Degraded);
            (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            end();
        }

        // The record back: the revocation made meanwhile is recorded, and the replica is Healthy again.
        await UntilExistsAsync(ring.Record.EntryFor(later));
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
        (await replica.FollowAsync(underEarlier)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await replica.FollowAsync(underLater)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RingRestoredDuringARecordOutage_KeepsTheKeyRefusedOnTheReconciledReplica()
    {
        using var ring = new RingDirectory();
        using var backup = new RingDirectory(provisioned: false);
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid revoked = KeyOf(ring.KeyFiles.Single());
        string underRevoked = await FirstNextAsync(replica);
        Guid replacement = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underReplacement = await IssuedUnderAsync(replica, replacement);
        await CaughtUpAsync(replica);
        CopyKeys(ring.Path, backup.Path);
        ring.Revoke(revoked);
        await UntilExistsAsync(ring.Record.EntryFor(revoked));

        Action end = Outage(ring.Record, "marker-hidden");
        try
        {
            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
            RestoreKeys(backup.Path, ring.Path);

            // The replica's set never shrinks, and it revokes the key on the share again even without the record.
            await UntilAsync(
                async () =>
                {
                    (await replica.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                    return ring.IsRevokedOnTheShare(revoked);
                },
                "the reinstated key is refused and revoked on the share again");
            (await replica.FollowAsync(underReplacement)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Degraded);
        }
        finally
        {
            end();
        }
    }

    [Fact]
    public async Task ReplicaRestartedDuringARecordOutage_IsNotReady_UntilTheRecordIsBack()
    {
        using var ring = new RingDirectory();
        using var backup = new RingDirectory(provisioned: false);
        string underRevoked;
        Guid revoked;
        using (SearchHost before = Replica(ring, timing: Fast))
        {
            revoked = KeyOf(ring.KeyFiles.Single());
            underRevoked = await FirstNextAsync(before);
            ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
            CopyKeys(ring.Path, backup.Path);
            ring.Revoke(revoked);
            await UntilExistsAsync(ring.Record.EntryFor(revoked));
        }

        // The worst case: the ring restored to before the revocation, and the record unreachable, as the replica restarts.
        RestoreKeys(backup.Path, ring.Path);
        Action end = Outage(ring.Record, "marker-hidden");
        using SearchHost restarted = Replica(ring, waitForReadiness: false, timing: Fast);
        try
        {
            HealthCheckResult health = await WaitForHealthAsync(restarted, h => h.Description?.Contains(ContinuationRevocationRecord.MarkerFileName, StringComparison.Ordinal) == true);
            health.Status.ShouldBe(HealthStatus.Unhealthy);
            (await restarted.FollowAsync(underRevoked)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            (await KeyRingHealthAsync(restarted)).Status.ShouldBe(HealthStatus.Unhealthy);
            ring.IsRevokedOnTheShare(revoked).ShouldBeFalse("nothing is reconciled while the record can't be read");
        }
        finally
        {
            end();
        }

        await restarted.WaitForReadinessAsync();
        (await restarted.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await restarted.FollowAsync(await FirstNextAsync(restarted))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // Fix 2: a revoke-all dated beyond the clock would revoke every key this replica could create, so none is created.
    [Fact]
    public async Task FutureRevokeAllEntry_ClosesTheGate_AndNoKeyIsCreated()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        string issued = await FirstNextAsync(replica);

        WriteEntry(ring.Record, RevocationEntry.ForBefore(DateTimeOffset.UtcNow + TimeSpan.FromHours(1), DateTimeOffset.UtcNow));

        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain("revocation record");
        for (int check = 0; check < 10; check++)
        {
            ring.KeyFiles.Length.ShouldBe(1);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        ShouldBeOutcome(await replica.FollowAsync(issued), HttpStatusCode.ServiceUnavailable, "transient");
    }

    [Fact]
    public async Task FutureRevokeAllInTheRing_IsNotRecorded_AndNoKeyIsCreated()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);

        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeAllKeys(DateTimeOffset.UtcNow + TimeSpan.FromHours(1), "test");
        }

        HealthCheckResult health = await WaitForHealthAsync(
            replica, h => h.Description?.Contains("after this replica's clock", StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Unhealthy);
        for (int check = 0; check < 10; check++)
        {
            ring.KeyFiles.Length.ShouldBe(1);
            ring.Record.Entries.ShouldBeEmpty();
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        ShouldBeOutcome(await replica.GetAsync(PagedQuery), HttpStatusCode.ServiceUnavailable, "transient");
    }

    // Fix 4: re-revoking on the share still takes the ring lock; a lock that stays busy is reported after three checks.
    [Fact]
    public async Task RecordedKeyWaitingOnABusyRingLock_IsRefused_AndDegradedAfterThreeChecks()
    {
        using var ring = new RingDirectory();
        string underRecorded;
        Guid recorded;
        using (SearchHost seed = Replica(ring, timing: Fast))
        {
            recorded = KeyOf(ring.KeyFiles.Single());
            underRecorded = await FirstNextAsync(seed);
        }

        ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
        WriteEntry(ring.Record, RevocationEntry.ForKey(recorded, DateTimeOffset.UtcNow));
        SearchHost replica;
        await using (FileStream peer = ring.HoldLock())
        {
            replica = Replica(ring, timing: Fast);
            HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
            health.Description.ShouldNotBeNull().ShouldContain("ring lock has been unavailable for");
            (await replica.FollowAsync(underRecorded)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            ring.IsRevokedOnTheShare(recorded).ShouldBeFalse();
        }

        using (replica)
        {
            await UntilAsync(() => Task.FromResult(ring.IsRevokedOnTheShare(recorded)), "the lock frees and the key is revoked on the share");
            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
        }
    }

    [Fact]
    public async Task RecordOutageWhileTheRingLockIsHeld_IsDegraded_AndKeepsServing()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid revoked = KeyOf(ring.KeyFiles.Single());
        string underRevoked = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);
        ring.Revoke(revoked);
        await UntilExistsAsync(ring.Record.EntryFor(revoked));

        await using FileStream peer = ring.HoldLock();
        Action end = Outage(ring.Record, "marker-hidden");
        try
        {
            HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
            health.Description.ShouldNotBeNull().ShouldContain(ContinuationRevocationRecord.MarkerFileName);
            (await replica.FollowAsync(underRevoked)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            end();
        }
    }

    // Decision A: record I/O never holds up the ring. A record that never answers is an outage for a reconciled replica,
    // which keeps refusing what it knows, keeps learning new revocations from the ring, and never piles up record calls.
    [Fact]
    public async Task RecordThatNeverAnswers_LeavesAReconciledReplicaDegraded_StillLearningRevocationsFromTheRing()
    {
        using var gate = new RecordGate();
        using var ring = new RingDirectory();
        ContinuationKeyRingTiming timing = Fast with { RecordTimeout = TimeSpan.FromMilliseconds(300) };
        using SearchHost replica = Replica(ring, timing: timing, configureServices: GateRecord(gate));
        Guid earlier = KeyOf(ring.KeyFiles.Single());
        string underEarlier = await FirstNextAsync(replica);
        Guid later = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underLater = await IssuedUnderAsync(replica, later);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);
        ring.Revoke(earlier);
        await UntilExistsAsync(ring.Record.EntryFor(earlier));

        gate.Close();
        int startedBefore = gate.Started;
        HealthCheckResult health = await WaitForHealthAsync(
            replica, h => h.Status == HealthStatus.Degraded && h.Description?.Contains("revocation record", StringComparison.Ordinal) == true);
        health.Description.ShouldNotBeNull().ShouldContain("didn't answer");
        (await replica.FollowAsync(underEarlier)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);

        ring.Revoke(later);
        await UntilAsync(async () => await RefusedAsync(replica, underLater), "a revocation made while the record hangs is refused");
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        (gate.Started - startedBefore).ShouldBeLessThanOrEqualTo(1, "no record call starts while the last one is stuck");
        gate.MostAtOnce.ShouldBe(1);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Degraded);

        gate.Open();
        await UntilExistsAsync(ring.Record.EntryFor(later));
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
    }

    [Fact]
    public async Task RecordThatNeverAnswers_KeepsAFreshReplicaNotReady()
    {
        using var gate = new RecordGate();
        using var ring = new RingDirectory();
        gate.Close();
        ContinuationKeyRingTiming timing = Fast with { RecordTimeout = TimeSpan.FromMilliseconds(300) };
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: timing, configureServices: GateRecord(gate));

        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Description?.Contains("didn't answer", StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Unhealthy);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
        gate.Started.ShouldBe(1);

        gate.Open();
        await replica.WaitForReadinessAsync();
    }

    // Decision A: recording needs no ring lock, so a replica whose ring is read-only still records what the ring revokes.
    [Fact]
    public async Task ReadOnlyRing_StillRecordsItsRevocations()
    {
        using var ring = new RingDirectory();
        using var elsewhere = new RecordDirectory();
        Guid revoked;
        using (SearchHost seed = Replica(ring, timing: Fast, record: elsewhere))
        {
            revoked = KeyOf(ring.KeyFiles.Single());
        }

        ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));
        ring.Revoke(revoked);
        ring.MakeReadOnly();
        try
        {
            using SearchHost replica = Replica(ring, timing: Fast);
            await UntilExistsAsync(ring.Record.EntryFor(revoked));
        }
        finally
        {
            ring.Restore();
        }
    }

    // Decision B: the marker carries the record's identity; an empty one is no marker.
    [Fact]
    public async Task MarkerWithoutAnId_IsNotProvisioned()
    {
        using var ring = new RingDirectory();
        SharedFiles.WriteAllText(ring.Record.MarkerPath, "  ");

        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast);
        HealthCheckResult health = await WaitForHealthAsync(
            replica, h => h.Description?.Contains(ContinuationRevocationRecord.MarkerFileName, StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Unhealthy);

        SharedFiles.WriteAllText(ring.Record.MarkerPath, Guid.NewGuid().ToString());
        await replica.WaitForReadinessAsync();
    }

    // Second review, 1: a revoke-all dated beyond the clock is a mistake. Once it is removed, nothing of it remains: no entry
    // recorded, no key revoked on the share, no new key, and links under the keys it covered redeem again.
    [Fact]
    public async Task FutureRevokeAllRemovedFromTheRing_LeavesNoTrace()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        Guid key = KeyOf(ring.KeyFiles.Single());
        string issued = await FirstNextAsync(replica);
        string[] before = Directory.GetFiles(ring.Path, "*.xml");
        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeAllKeys(DateTimeOffset.UtcNow + TimeSpan.FromHours(1), "mistake");
        }

        string mistake = Directory.GetFiles(ring.Path, "*.xml").Except(before).Single();
        await WaitForHealthAsync(replica, h => h.Description?.Contains("after this replica's clock", StringComparison.Ordinal) == true);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        SharedFiles.Delete(mistake);

        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        ring.Record.Entries.ShouldBeEmpty();
        ring.IsRevokedOnTheShare(key).ShouldBeFalse();
        ring.KeyFiles.Length.ShouldBe(1);
        (await replica.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
    }

    // Second review, 2: a call that never returns is replaced once, after the ceiling; the replacement can then succeed.
    [Fact]
    public async Task RecordCallStuckPastTheCeiling_IsReplacedOnce_AndTheReplacementCanSucceed()
    {
        using var gate = new RecordGate();
        using var ring = new RingDirectory();
        ContinuationKeyRingTiming timing = Fast with { RecordTimeout = TimeSpan.FromMilliseconds(300), RecordStuckCeiling = TimeSpan.FromSeconds(3) };
        using SearchHost replica = Replica(ring, timing: timing, configureServices: GateRecord(gate));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);

        int startedBefore = gate.Started;
        gate.CloseFor(1);
        await WaitForHealthAsync(replica, h => h.Description?.Contains("didn't answer", StringComparison.Ordinal) == true);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        (gate.Started - startedBefore).ShouldBe(1, "no call starts before the ceiling");

        // The record answers new calls again; only the stuck one never returns.
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
        gate.MostAtOnce.ShouldBe(2, "the stuck call and its one replacement");
    }

    // Juniper, 3: a record that never answers costs at most one replacement, ever: two calls outstanding in total.
    [Fact]
    public async Task RecordThatNeverAnswers_NeverHasMoreThanTwoCallsOutstanding()
    {
        using var gate = new RecordGate();
        using var ring = new RingDirectory();
        ContinuationKeyRingTiming timing = Fast with { RecordTimeout = TimeSpan.FromMilliseconds(300), RecordStuckCeiling = TimeSpan.FromSeconds(2) };
        using SearchHost replica = Replica(ring, timing: timing, configureServices: GateRecord(gate));
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);

        int startedBefore = gate.Started;
        gate.Close();
        await UntilAsync(() => Task.FromResult(gate.Started - startedBefore >= 2), "the stuck call is replaced after the ceiling");

        // Through a third ceiling and more: both calls are still stuck, and no third one starts.
        await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        (gate.Started - startedBefore).ShouldBe(2);
        gate.MostAtOnce.ShouldBe(2);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Degraded);
    }

    // Second review, 3: an entry a peer records reaches this replica's gate even while its ring can't be read.
    [Fact]
    public async Task EntryRecordedByAPeerDuringARingOutage_IsRefusedWithinACheck()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid older = KeyOf(ring.KeyFiles.Single());
        string underOlder = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);
        (await replica.FollowAsync(underOlder)).StatusCode.ShouldBe(HttpStatusCode.OK, "before the outage");

        string hidden = ring.MarkerPath + ".hidden";
        SharedFiles.Move(ring.MarkerPath, hidden);
        try
        {
            await WaitForHealthAsync(
                replica, h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true);
            (await replica.FollowAsync(underOlder)).StatusCode.ShouldBe(HttpStatusCode.OK);

            WriteEntry(ring.Record, RevocationEntry.ForKey(older, DateTimeOffset.UtcNow));

            await UntilAsync(async () => await RefusedAsync(replica, underOlder), "the peer's entry is refused while the ring can't be read");
            (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            SharedFiles.Move(hidden, ring.MarkerPath);
        }
    }

    // Round 4, 2: an entry is known by its name. Damaged content with a readable name is honoured from the name, never
    // repaired, and leaves the replica ready but Degraded, naming the file.
    [Theory]
    [InlineData("empty")]
    [InlineData("garbage")]
    [InlineData("other-key")]
    public async Task DamagedKeyEntry_IsHonouredFromItsName_AndTheReplicaStaysReady(string damage)
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid first = KeyOf(ring.KeyFiles.Single());
        string underFirst = await FirstNextAsync(replica);
        Guid second = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underSecond = await IssuedUnderAsync(replica, second);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);

        string name = $"revoked-{first:N}.json";
        string path = Path.Combine(ring.Record.Path, name);
        byte[] content = damage switch
        {
            "empty" => [],
            "garbage" => "{\"v\":1,\"key\":"u8.ToArray(),
            _ => RevocationEntry.ForKey(second, DateTimeOffset.UtcNow).Content.ToArray(),
        };
        SharedFiles.WriteAllBytes(path, content);

        HealthCheckResult health = await WaitForHealthAsync(
            replica, h => h.Status == HealthStatus.Degraded && h.Description?.Contains(name, StringComparison.Ordinal) == true);
        health.Description.ShouldNotBeNull().ShouldContain("honoured from its name");
        health.Description.ShouldNotContain(ring.Record.Path);
        await UntilAsync(async () => await RefusedAsync(replica, underFirst), "the key the file's name gives is refused");

        // The content names another key: both are refused, the one from the content only here, never recorded or
        // revoked on the share on the strength of a damaged file.
        (await replica.FollowAsync(underSecond)).StatusCode.ShouldBe(damage == "other-key" ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await replica.WaitForReadinessAsync();

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        (await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)).ShouldBe(content, "the damaged file is never rewritten");
        File.Exists(ring.Record.EntryFor(second)).ShouldBeFalse();
        ring.IsRevokedOnTheShare(second).ShouldBeFalse();
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("garbage")]
    public async Task DamagedRevokeAllEntry_IsHonouredFromItsName_AndTheReplicaStaysReady(string damage)
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid first = KeyOf(ring.KeyFiles.Single());
        string underFirst = await FirstNextAsync(replica);
        DateTimeOffset created;
        using (ServiceProvider reader = ring.Writer())
        {
            created = reader.GetRequiredService<IKeyManager>().GetAllKeys().Single(k => k.KeyId == first).CreationDate;
        }

        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);

        string name = $"revoked-before-{created.AddTicks(1).UtcTicks}.json";
        SharedFiles.WriteAllBytes(
            Path.Combine(ring.Record.Path, name), damage == "empty" ? [] : "not json"u8.ToArray());

        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded && h.Description?.Contains(name, StringComparison.Ordinal) == true);
        await UntilAsync(async () => await RefusedAsync(replica, underFirst), "keys created before the name's date are refused");
        (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DamagedRevokeAllEntryNamingADateBeyondTheClock_ClosesTheGate()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        string issued = await FirstNextAsync(replica);

        string name = $"revoked-before-{(DateTimeOffset.UtcNow + TimeSpan.FromHours(1)).UtcTicks}.json";
        SharedFiles.WriteAllBytes(Path.Combine(ring.Record.Path, name), "not json"u8.ToArray());

        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain(ContinuationKeyRingSettings.SectionName + ":RevocationsPath");
        ShouldBeOutcome(await replica.FollowAsync(issued), HttpStatusCode.ServiceUnavailable, "transient");
        ring.KeyFiles.Length.ShouldBe(1);
    }

    // Copilot on 2f2d22b, 3: an entry whose name reads but whose content can't (access denied, an I/O error on that file)
    // is damaged like unparseable content: honoured from its name, and the rest of the record still applies.
    [Fact]
    public async Task EntryWhoseContentCantBeRead_IsHonouredFromItsName_AndTheRestOfTheRecordApplies()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid first = KeyOf(ring.KeyFiles.Single());
        string underFirst = await FirstNextAsync(replica);
        Guid second = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underSecond = await IssuedUnderAsync(replica, second);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);

        RevocationEntry unreadable = RevocationEntry.ForKey(first, DateTimeOffset.UtcNow);
        string path = Path.Combine(ring.Record.Path, unreadable.FileName);
        UnreadableFile entryFile = WriteUnreadable(path, unreadable.Content.ToArray());
        try
        {
            WriteEntry(ring.Record, RevocationEntry.ForKey(second, DateTimeOffset.UtcNow));

            HealthCheckResult health = await WaitForHealthAsync(
                replica, h => h.Status == HealthStatus.Degraded && h.Description?.Contains(unreadable.FileName, StringComparison.Ordinal) == true);
            health.Description.ShouldNotBeNull().ShouldContain("honoured from its name");
            health.Description.ShouldNotContain(ring.Record.Path);
            await UntilAsync(async () => await RefusedAsync(replica, underFirst), "the key the unreadable entry's name gives is refused");
            await UntilAsync(async () => await RefusedAsync(replica, underSecond), "the record's other entry is applied");
            (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
            await replica.WaitForReadinessAsync();
        }
        finally
        {
            entryFile.Remove();
        }
    }

    // Copilot on 2f2d22b, 2: a key write the share refuses fails the check, but what the check saw revoked is recorded all
    // the same; after the ring is restored to before the revocation, a restarted replica still refuses the key.
    [Fact]
    public async Task RevocationIsRecorded_WhenTheKeyWriteThatFollowsItFails()
    {
        using var ring = new RingDirectory();
        using var open = new ManualResetEventSlim(initialState: true);
        int failWrites = 0;
        string underOnly;
        Guid only;
        using (SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, failWrites: () => Volatile.Read(ref failWrites) == 1)))
        {
            only = KeyOf(ring.KeyFiles.Single());
            underOnly = await FirstNextAsync(replica);
            string[] before = Directory.GetFiles(ring.Path, "*.xml");

            // The only key is revoked, so the check needs a new one, and writing it fails every time.
            Volatile.Write(ref failWrites, 1);
            ring.Revoke(only);
            await UntilAsync(() => Task.FromResult(File.Exists(ring.Record.EntryFor(only))), "the revocation is recorded though the key write fails");
            ring.KeyFiles.Length.ShouldBe(1);
            (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);

            // A restore to before the revocation.
            foreach (string file in Directory.GetFiles(ring.Path, "*.xml").Except(before))
            {
                SharedFiles.Delete(file);
            }
        }

        using SearchHost restarted = Replica(ring, timing: Fast);
        (await restarted.FollowAsync(underOnly)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await UntilAsync(() => Task.FromResult(ring.IsRevokedOnTheShare(only)), "the restarted replica revokes the key on the share again");
    }

    // Coordinator ruling: every check whose record read was usable ends with the bounded capture, whatever happened to
    // the ring. A revocation seen while the record was down is written the moment the record answers, even while the ring
    // is unmounted, so a later ring restore and restart can't lose it.
    [Fact]
    public async Task RevocationSeenWhileTheRecordWasDown_IsRecordedWhenItAnswers_EvenWithTheRingUnmounted()
    {
        using var ring = new RingDirectory();
        Guid old;
        string underOld;
        Dictionary<string, byte[]> backup;
        string hiddenMarker = ring.MarkerPath + ".hidden";
        using (SearchHost replica = Replica(ring, timing: Fast))
        {
            old = KeyOf(ring.KeyFiles.Single());
            underOld = await FirstNextAsync(replica);
            Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
            await IssuedUnderAsync(replica, current);
            await CaughtUpAsync(replica);
            backup = ring.KeyFiles.ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);

            // The record is down; the revocation is seen and refused, but can't be recorded.
            ring.Record.MakeUnreadable();
            try
            {
                await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
                ring.Revoke(old);
                await UntilAsync(async () => await RefusedAsync(replica, underOld), "the replica refuses the revoked key");
                File.Exists(ring.Record.EntryFor(old)).ShouldBeFalse();

                // The ring goes away before the record comes back.
                SharedFiles.Move(ring.MarkerPath, hiddenMarker);
                await WaitForHealthAsync(replica, h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true);
            }
            finally
            {
                ring.Record.Restore();
            }

            await UntilAsync(() => Task.FromResult(File.Exists(ring.Record.EntryFor(old))), "the revocation is recorded while the ring is still unmounted");
            File.Exists(ring.MarkerPath).ShouldBeFalse("the ring is still unmounted");
        }

        // The ring comes back restored from before the revocation, and a replica starts on it.
        foreach (string file in Directory.GetFiles(ring.Path, "*.xml").Where(f => !backup.ContainsKey(Path.GetFileName(f))))
        {
            SharedFiles.Delete(file);
        }

        foreach ((string name, byte[] content) in backup)
        {
            ring.WriteOwnerOnly(name, content);
        }

        SharedFiles.Move(hiddenMarker, ring.MarkerPath);
        ring.IsRevokedOnTheShare(old).ShouldBeFalse();
        using SearchHost restarted = Replica(ring, timing: Fast);
        (await restarted.FollowAsync(underOld)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // The same with a key found exposed (Linux only: the scan judges file modes): the check stops before the ring's work,
    // and the capture still runs.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task RevocationSeenWhileTheRecordWasDown_IsRecordedWhenItAnswers_EvenWithAKeyExposed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "An exposed key is judged by Linux file modes.");
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid old = KeyOf(ring.KeyFiles.Single());
        string underOld = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);

        ring.Record.MakeUnreadable();
        string currentFile = Path.Combine(ring.Path, $"key-{current:D}.xml");
        try
        {
            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
            ring.Revoke(old);
            await UntilAsync(async () => await RefusedAsync(replica, underOld), "the replica refuses the revoked key");
            File.SetUnixFileMode(currentFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);
        }
        finally
        {
            ring.Record.Restore();
        }

        try
        {
            await UntilAsync(() => Task.FromResult(File.Exists(ring.Record.EntryFor(old))), "the revocation is recorded while a key is exposed");
            (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy, "the exposed key is still reported");
        }
        finally
        {
            File.SetUnixFileMode(currentFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // Item 1 (coordinator): a read that learns a revocation and then fails is taken in; if that revocation covers the key
    // Data Protection serves, no link can be issued here, so the replica isn't ready, as after a clean read, even with the
    // ring down too.
    [Fact]
    public async Task ServingKeyRevokedByAReadThatThenFails_IsNotReady_EvenWithTheRingDown()
    {
        using var ring = new RingDirectory();
        using var gate = new RecordGate();
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: GateRecord(gate));
        Guid serving = KeyOf(ring.KeyFiles.Single());
        string issued = await FirstNextAsync(replica);

        ring.DenyListing();
        try
        {
            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
            gate.AfterRead = reading => reading with { Status = RevocationRecordStatus.Unavailable, Problem = "The revocation record failed part-way through a read." };
            WriteEntry(ring.Record, RevocationEntry.ForKey(serving, DateTimeOffset.UtcNow));

            await UntilAsync(async () => await RefusedAsync(replica, issued), "the key the failed read learned is refused");
            HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);
            health.Description.ShouldNotBeNull().ShouldContain(serving.ToString());
            ShouldBeOutcome(await replica.GetAsync(PagedQuery), HttpStatusCode.ServiceUnavailable, "transient");
        }
        finally
        {
            ring.Restore();
        }
    }

    // Item 2 (Juniper): the capture at the end of a check that returned early (here, the ring unmounted) reports what it
    // couldn't write, in the state that check already published, without changing its status.
    [Fact]
    public async Task UnwrittenRevocation_IsReported_WhenTheCheckReturnedEarly()
    {
        using var ring = new RingDirectory();
        using var gate = new RecordGate();
        ContinuationKeyRingTiming timing = Fast with { RecordTimeout = TimeSpan.FromMilliseconds(300) };
        using SearchHost replica = Replica(ring, timing: timing, configureServices: GateRecord(gate));
        Guid old = KeyOf(ring.KeyFiles.Single());
        string underOld = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);

        string hidden = ring.MarkerPath + ".hidden";
        SharedFiles.Move(ring.MarkerPath, hidden);
        try
        {
            HealthCheckResult unmounted = await WaitForHealthAsync(
                replica, h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true);
            SharedFiles.Move(hidden, ring.MarkerPath);

            // Seen while the ring is mounted, never written: every write overruns the record timeout, then fails.
            gate.WriteDelay = TimeSpan.FromMilliseconds(500);
            gate.WriteFault = () => new IOException("The record's storage timed out.");
            ring.Revoke(old);
            await UntilAsync(async () => await RefusedAsync(replica, underOld), "the replica refuses the revoked key");

            // A check has seen it and couldn't write it (Data Protection's own refresh may refuse the link first).
            await WaitForHealthAsync(replica, h => h.Description?.Contains("waits to be recorded", StringComparison.Ordinal) == true);
            SharedFiles.Move(ring.MarkerPath, hidden);

            HealthCheckResult health = await WaitForHealthAsync(
                replica,
                h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true
                    && h.Description.Contains("waits to be recorded", StringComparison.Ordinal));
            health.Status.ShouldBe(unmounted.Status, "the warning changes nothing about the ring's outcome");
            File.Exists(ring.Record.EntryFor(old)).ShouldBeFalse();
        }
        finally
        {
            if (File.Exists(hidden))
            {
                SharedFiles.Move(hidden, ring.MarkerPath);
            }
        }
    }

    // Item 3 (Juniper): whatever the record store throws on a write is an unwritten revocation, retried next check; it
    // never fails the check.
    [Fact]
    public async Task RecordWriteThatThrowsAnything_IsAnUnwrittenRevocation_NotAFailedCheck()
    {
        using var ring = new RingDirectory();
        using var gate = new RecordGate();
        using var logs = new LogCapture();
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: services =>
        {
            GateRecord(gate)(services);
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs);
        });
        Guid old = KeyOf(ring.KeyFiles.Single());
        string underOld = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);

        gate.WriteFault = () => new InvalidOperationException("The record store is in a bad state.");
        ring.Revoke(old);
        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Description?.Contains("waits to be recorded", StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Degraded);
        replica.Services.GetRequiredService<ContinuationKeyGate>().State.Outcome.ShouldBe(KeyRingOutcome.Checked);
        (await replica.FollowAsync(underOld)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        int attempts = Volatile.Read(ref gate.WritesAttempted);
        await UntilAsync(() => Task.FromResult(Volatile.Read(ref gate.WritesAttempted) > attempts), "the next check retries the write");
        logs.Messages.ShouldNotContain(m => m.Contains("check failed", StringComparison.Ordinal));

        gate.WriteFault = null;
        await UntilAsync(() => Task.FromResult(File.Exists(ring.Record.EntryFor(old))), "the write succeeds once the store recovers");
    }

    // Item 3 (Juniper): when the ring's own work throws, the capture in the check's finally runs; a record store that throws
    // there too must not hide the ring's exception.
    [Fact]
    public async Task RecordWriteThatThrows_DoesNotMaskTheRingsOwnFailure()
    {
        using var ring = new RingDirectory();
        using var gate = new RecordGate();
        using var logs = new LogCapture();
        using var open = new ManualResetEventSlim(initialState: true);
        int failWrites = 0;
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: services =>
        {
            GateKeyReads(open, failWrites: () => Volatile.Read(ref failWrites) == 1)(services);
            GateRecord(gate)(services);
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(logs);
        });
        Guid only = KeyOf(ring.KeyFiles.Single());
        await FirstNextAsync(replica);

        // The only key revoked: the check must create one, and the share refuses the write (IOException); the capture that
        // follows meets a record store that throws something else.
        gate.WriteFault = () => new InvalidOperationException("The record store is in a bad state.");
        Volatile.Write(ref failWrites, 1);
        ring.Revoke(only);
        await UntilAsync(
            () => Task.FromResult(logs.Messages.Count(m => m.Contains("check failed", StringComparison.Ordinal)) >= 2),
            "checks fail on the ring's own write");

        logs.Messages.Where(m => m.Contains("check failed", StringComparison.Ordinal)).ShouldAllBe(m => m.Contains("(IOException)", StringComparison.Ordinal));
        replica.Services.GetRequiredService<ContinuationKeyGate>().State.Outcome.ShouldBe(KeyRingOutcome.Failed);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    // r3 (coordinator): the name is judged before the file is touched; a file whose inspection fails (its link or mode
    // can't be read: a stale handle, an I/O error, a file removed meanwhile) is honoured from its name, reported, and the
    // read goes on to the next file. An unreadable name is still Invalid; a revoke-all beyond the clock is never taken in.
    [Theory]
    [InlineData("key")]
    [InlineData("unreadable")]
    [InlineData("beyond-skew")]
    public void EntryWhoseInspectionFails_IsHonouredFromItsName_AndEveryOtherFileIsRead(string name)
    {
        using var directory = new RecordDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Named to sort first on a file system that lists in name order, so a read that gives up there reads nothing else.
        Guid failingKey = Guid.Parse("00000000-0000-0000-0000-000000000001");
        string failing = name switch
        {
            "key" => RevocationEntry.ForKey(failingKey, now).FileName,
            "unreadable" => $"revoked-{failingKey:N}.jsn",
            _ => RevocationEntry.ForBefore(now + TimeSpan.FromDays(1), now).FileName,
        };
        SharedFiles.WriteAllBytes(Path.Combine(directory.Path, failing), RevocationEntry.ForKey(failingKey, now).Content.ToArray());
        RevocationEntry[] others =
        [
            RevocationEntry.ForKey(Guid.NewGuid(), now),
            RevocationEntry.ForKey(Guid.NewGuid(), now),
            RevocationEntry.ForKey(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), now),
            RevocationEntry.ForBefore(now - TimeSpan.FromDays(1), now),
        ];
        foreach (RevocationEntry entry in others)
        {
            WriteEntry(directory, entry);
        }

        RevocationRecordReading reading = new ContinuationRevocationRecord(
            new DirectoryInfo(directory.Path),
            file =>
            {
                if (file.Name == failing)
                {
                    throw new IOException("A stale file handle.");
                }
            }).Read(new RevocationRecordSink());

        reading.Status.ShouldBe(name == "key" ? RevocationRecordStatus.Unavailable : RevocationRecordStatus.Invalid);
        reading.Problem.ShouldNotBeNull().ShouldContain(failing);
        reading.Problem.ShouldNotContain(directory.Path);
        reading.Entries.Select(e => e.FileName).ShouldBe(
            [.. others.Select(e => e.FileName), .. name == "key" ? [failing] : Array.Empty<string>()], ignoreOrder: true);
        reading.Entries.ShouldAllBe(e => e.Before == null || e.Before <= DateTimeOffset.UtcNow + ContinuationKeyRing.MaxClockSkew);
        reading.Doubtful.ShouldBeEmpty("a file that can't be inspected has its content never read");
        if (name == "key")
        {
            reading.Damaged.ShouldBe([failing]);
        }

    }

    // Copilot on 2377008: every entry with the prefix is listed whatever the case of its name, so a name the reader can't use
    // closes the gate on every system alike; before, Linux skipped it without a word.
    [Fact]
    public void EntryWhoseNameDiffersOnlyInCase_IsInvalid_OnEverySystem()
    {
        using var directory = new RecordDirectory();
        RevocationEntry entry = RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow);
        string upper = "REVOKED-" + entry.FileName["revoked-".Length..];
        SharedFiles.WriteAllBytes(Path.Combine(directory.Path, upper), entry.Content.ToArray());

        RevocationRecordReading reading = new ContinuationRevocationRecord(new DirectoryInfo(directory.Path)).Read(new RevocationRecordSink());

        reading.Status.ShouldBe(RevocationRecordStatus.Invalid);
        reading.Problem.ShouldNotBeNull().ShouldContain(upper);
    }

    // Round 5 (Juniper): independent of the order the file system lists entries in. Whichever file the read visits first fails
    // its inspection, and every other file is still read; the failing one is honoured from its name.
    [Fact]
    public void FirstFileVisited_WhoseInspectionFails_DoesNotStopTheRead()
    {
        using var directory = new RecordDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        RevocationEntry[] entries = [.. Enumerable.Range(0, 4).Select(_ => RevocationEntry.ForKey(Guid.NewGuid(), now))];
        foreach (RevocationEntry entry in entries)
        {
            WriteEntry(directory, entry);
        }

        string? first = null;
        RevocationRecordReading reading = new ContinuationRevocationRecord(
            new DirectoryInfo(directory.Path),
            file =>
            {
                first ??= file.Name;
                if (file.Name == first)
                {
                    throw new IOException("A stale file handle.");
                }
            }).Read(new RevocationRecordSink());

        first.ShouldNotBeNull();
        reading.Status.ShouldBe(RevocationRecordStatus.Unavailable);
        reading.Problem.ShouldNotBeNull().ShouldContain(first);
        reading.Entries.Select(e => e.FileName).ShouldBe(entries.Select(e => e.FileName), ignoreOrder: true);
        reading.Damaged.ShouldBe([first]);
    }

    // r3 (coordinator): a reconciled replica learning a key a peer has just recorded, from an entry it can't inspect, refuses
    // it at once (the name is enough) and goes on refusing it once the file is removed and the record reads clean.
    [Fact]
    public async Task EntryAPeerRecords_WhoseInspectionFails_IsRefusedAtOnce_AndStaysRefusedOnceRemoved()
    {
        using var ring = new RingDirectory();
        int failing = 0;
        string? failingName = null;
        void Inspecting(FileSystemInfo file)
        {
            if (Volatile.Read(ref failing) == 1 && file.Name == failingName)
            {
                throw new IOException("A stale file handle.");
            }
        }

        using SearchHost replica = Replica(ring, timing: Fast, configureServices: services =>
            services.AddSingleton<IContinuationRevocationRecord>(new ContinuationRevocationRecord(new DirectoryInfo(ring.Record.Path), Inspecting)));
        ContinuationKeyGate gate = replica.Services.GetRequiredService<ContinuationKeyGate>();
        Guid old = KeyOf(ring.KeyFiles.Single());
        string underOld = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);

        RevocationEntry recorded = RevocationEntry.ForKey(old, DateTimeOffset.UtcNow);
        string path = Path.Combine(ring.Record.Path, recorded.FileName);
        failingName = recorded.FileName;
        Volatile.Write(ref failing, 1);
        WriteEntry(ring.Record, recorded);

        await UntilAsync(async () => await RefusedAsync(replica, underOld), "the key the entry's name gives is refused at once");
        HealthCheckResult health = await HealthAfterACheckAsync(replica);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description.ShouldNotBeNull().ShouldContain(recorded.FileName);
        (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // The file goes, and the failure with it; the record reads clean: still refused, and the entry is written back.
        SharedFiles.Delete(path);
        Volatile.Write(ref failing, 0);
        await UntilAsync(
            () => Task.FromResult(gate.State.Record.Status == RevocationRecordStatus.Read && File.Exists(path)),
            "the record reads clean and the entry is written back");
        for (int sample = 0; sample < 5; sample++)
        {
            (await replica.FollowAsync(underOld)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    // Round 4, 1: a power loss can't be simulated here; what can be checked is that an entry is complete under its final
    // name, no temporary file is left, and an existing file (even a damaged one) is never overwritten.
    [Fact]
    public void WrittenEntry_IsCompleteUnderItsName_LeavesNoTemporaryFile_AndNeverOverwrites()
    {
        using var directory = new RecordDirectory();
        var record = new ContinuationRevocationRecord(new DirectoryInfo(directory.Path));
        RevocationEntry entry = RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow);
        record.Write(entry);
        File.ReadAllBytes(Path.Combine(directory.Path, entry.FileName)).ShouldBe(entry.Content.ToArray());

        RevocationEntry damaged = RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow);
        string damagedPath = Path.Combine(directory.Path, damaged.FileName);
        SharedFiles.WriteAllText(damagedPath, "not json");
        record.Write(damaged);
        File.ReadAllText(damagedPath).ShouldBe("not json");
        Directory.GetFiles(directory.Path, "*.tmp").ShouldBeEmpty();
    }

    // Juniper, 4: record writes come after the ring's own work and share one time budget per check, so slow record
    // storage never delays a successor key; the writes left over finish in later checks.
    [Fact]
    public async Task SlowRecordWrites_NeverDelayTheSuccessor_AndFinishInLaterChecks()
    {
        using var gate = new RecordGate { WriteDelay = TimeSpan.FromSeconds(1) };
        using var ring = new RingDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid[] revoked = [.. Enumerable.Range(0, 5).Select(_ => ring.CreateKey(now - TimeSpan.FromDays(10), now + TimeSpan.FromDays(80)).KeyId)];
        foreach (Guid key in revoked)
        {
            ring.Revoke(key);
        }

        // Expires within the 3-day lead, so the first check must write a successor.
        ring.CreateKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(1));
        ContinuationKeyRingTiming timing = Fast with { RecordTimeout = TimeSpan.FromSeconds(1.5) };
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: timing, configureServices: GateRecord(gate));

        await UntilAsync(() => Task.FromResult(ring.KeyFiles.Length == 7), "the successor is written");
        ring.Record.Entries.Length.ShouldBeLessThan(revoked.Length, "the successor didn't wait for the record writes");
        await UntilAsync(() => Task.FromResult(revoked.All(k => File.Exists(ring.Record.EntryFor(k)))), "every revocation is recorded in later checks", seconds: 60);
    }

    // Juniper, 5: a shared ring without a record still reports the ring's own warnings.
    [Fact]
    public async Task SharedRingWithoutARecord_StillReportsTheRingsOwnWarnings()
    {
        using var ring = new RingDirectory();
        ring.CreateKey(DateTimeOffset.UtcNow - TimeSpan.FromDays(1), DateTimeOffset.UtcNow + TimeSpan.FromDays(1));
        await using FileStream peer = ring.HoldLock();
        using SearchHost replica = SearchHost.Start(setup =>
        {
            Shared(setup, ring);
            setup.Settings.Remove($"{ContinuationKeyRingSettings.SectionName}:RevocationsPath");
            setup.ConfigureServices = services => services.AddSingleton(Fast);
        });

        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Description?.Contains("ring lock", StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Degraded);
        health.Description.ShouldNotBeNull().ShouldContain("RevocationsPath");
    }

    // Juniper, 6: reading the record alone doesn't reconcile it; the same check must also read the ring.
    [Fact]
    public async Task RecordReadWhileTheRingCantBe_IsNotReconciled()
    {
        using var ring = new RingDirectory();
        string ringHidden = ring.MarkerPath + ".hidden";
        string recordHidden = ring.Record.MarkerPath + ".hidden";
        SharedFiles.Move(ring.MarkerPath, ringHidden);
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast);
        await WaitForHealthAsync(replica, h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true);

        // The record was read in every check so far, the ring in none: losing the record now keeps the replica out.
        SharedFiles.Move(ring.Record.MarkerPath, recordHidden);
        SharedFiles.Move(ringHidden, ring.MarkerPath);
        HealthCheckResult health = await WaitForHealthAsync(
            replica, h => h.Description?.Contains(ContinuationRevocationRecord.MarkerFileName, StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Unhealthy);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);

        SharedFiles.Move(recordHidden, ring.Record.MarkerPath);
        await replica.WaitForReadinessAsync();
    }

    // Next round, 1: what a failed read had already parsed is kept; a revocation read once is never forgotten.
    [Fact]
    public async Task EntryReadBeforeTheReadFailed_IsKept_AndWrittenBackOnceTheRecordReadsClean()
    {
        using var ring = new RingDirectory();
        string underRecorded;
        Guid recorded;
        using (SearchHost seed = Replica(ring, timing: Fast))
        {
            recorded = KeyOf(ring.KeyFiles.Single());
            underRecorded = await FirstNextAsync(seed);
        }

        ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90));

        // A valid entry, and a file whose name can't be read: every read fails. Directory order isn't defined (hash order
        // on ext4), so the read may meet the bad name first; the gate makes every failed read the one that parsed the valid
        // entry first, which is the reading this test is about, whatever the order.
        RevocationEntry valid = RevocationEntry.ForKey(recorded, DateTimeOffset.UtcNow);
        WriteEntry(ring.Record, valid);
        string bad = Path.Combine(ring.Record.Path, "revoked-zz.json");
        SharedFiles.WriteAllText(bad, "?");
        using var gate = new RecordGate
        {
            AfterRead = reading => reading.Status == RevocationRecordStatus.Invalid && !reading.Entries.Any(e => e.FileName == valid.FileName)
                ? reading with { Entries = [.. reading.Entries, valid] }
                : reading,
        };
        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast, configureServices: GateRecord(gate));
        await WaitForHealthAsync(replica, h => h.Description?.Contains("revoked-zz.json", StringComparison.Ordinal) == true);

        // Both files go before the record ever reads clean; from here every read is the store's own.
        SharedFiles.Delete(ring.Record.EntryFor(recorded));
        SharedFiles.Delete(bad);
        gate.AfterRead = null;

        await replica.WaitForReadinessAsync();
        (await replica.FollowAsync(underRecorded)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await UntilExistsAsync(ring.Record.EntryFor(recorded));
    }

    private static Guid KeyOf(string keyFile) => Guid.Parse(Path.GetFileNameWithoutExtension(keyFile)["key-".Length..]);

    // A directory link any user can create: a junction on Windows, a symbolic link elsewhere.
    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        mklink.WaitForExit(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        mklink.ExitCode.ShouldBe(0);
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

    // The ring's key files as a backup holds them: keys only, no revocations.
    private static void CopyKeys(string ring, string backup)
    {
        foreach (string key in Directory.GetFiles(ring, "key-*.xml"))
        {
            SharedFiles.Copy(key, Path.Combine(backup, Path.GetFileName(key)));
        }
    }

    // Puts the ring's files back to the backup's, as a restore would: each key file replaced whole, in one step, and every
    // file the backup lacks (the revocation) removed. Running replicas never see a ring without its keys.
    private static void RestoreKeys(string backup, string ring)
    {
        foreach (string key in Directory.GetFiles(backup, "key-*.xml"))
        {
            string staged = Path.Combine(ring, $"{Guid.NewGuid():N}.restoring");
            SharedFiles.Copy(key, staged);
            SharedFiles.Move(staged, Path.Combine(ring, Path.GetFileName(key)), overwrite: true);
        }

        foreach (string file in Directory.GetFiles(ring, "*.xml").Where(f => !File.Exists(Path.Combine(backup, Path.GetFileName(f)))))
        {
            SharedFiles.Delete(file);
        }
    }

    private static Action Outage(RecordDirectory record, string kind)
    {
        if (kind == "marker-hidden")
        {
            string hidden = record.MarkerPath + ".hidden";
            SharedFiles.Move(record.MarkerPath, hidden);
            return () => SharedFiles.Move(hidden, record.MarkerPath);
        }

        record.MakeUnreadable();
        return record.Restore;
    }
}
