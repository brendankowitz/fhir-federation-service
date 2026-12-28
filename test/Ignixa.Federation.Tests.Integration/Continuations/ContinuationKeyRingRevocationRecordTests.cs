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
        (await WaitForHealthAsync(first, h => h.Status == HealthStatus.Healthy)).Status.ShouldBe(HealthStatus.Healthy);
        (await WaitForHealthAsync(second, h => h.Status == HealthStatus.Healthy)).Status.ShouldBe(HealthStatus.Healthy);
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

    // Astra's second criterion.
    [Theory]
    [InlineData("missing-marker")]
    [InlineData("corrupt-entry")]
    [InlineData("misnamed-entry")]
    public async Task Readiness_StaysBlocked_WhileTheRecordIsMissingOrIncomplete(string fault)
    {
        using var ring = new RingDirectory();
        string bad = Path.Combine(ring.Record.Path, $"revoked-{Guid.NewGuid():N}.json");
        switch (fault)
        {
            case "missing-marker":
                File.Delete(ring.Record.MarkerPath);
                break;
            case "corrupt-entry":
                await File.WriteAllTextAsync(bad, "{\"v\":1,\"key\":", TestContext.Current.CancellationToken);
                break;
            default:
                await File.WriteAllBytesAsync(bad, RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow).Content.ToArray(), TestContext.Current.CancellationToken);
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
            await File.WriteAllTextAsync(ring.Record.MarkerPath, "provisioned", TestContext.Current.CancellationToken);
        }
        else
        {
            File.Delete(bad);
        }

        await replica.WaitForReadinessAsync();
        (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy)).Status.ShouldBe(HealthStatus.Healthy);
        (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("corrupt-entry")]
    [InlineData("misnamed-entry")]
    public async Task EntryThatCantBeTrusted_ClosesTheGateOnARunningReplica_UntilItIsFixed(string fault)
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        (await WaitForCheckedHealthAsync(replica)).Status.ShouldBe(HealthStatus.Healthy);
        string issued = await FirstNextAsync(replica);

        string bad = Path.Combine(ring.Record.Path, $"revoked-{Guid.NewGuid():N}.json");
        await File.WriteAllBytesAsync(
            bad,
            fault == "corrupt-entry" ? "not json"u8.ToArray() : RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow).Content.ToArray(),
            TestContext.Current.CancellationToken);

        (await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy)).Description.ShouldNotBeNull().ShouldContain("revocation record");
        (await replica.FollowAsync(issued)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
        (await replica.GetAsync(PagedQuery)).StatusCode.ShouldNotBe(HttpStatusCode.OK);

        File.Delete(bad);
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
                replica, h => h.Description?.Contains("revocation record can't be written", StringComparison.Ordinal) == true);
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

        File.Delete(entry);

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
            (await replica.FollowAsync(underCurrent)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
            (await replica.GetAsync(PagedQuery)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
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
        File.WriteAllText(Path.Combine(record, ContinuationRevocationRecord.MarkerFileName), "record");

        Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
        {
            Shared(setup, ring);
            setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:RevocationsPath"] = record;
        })).Message.ShouldContain("RevocationsPath must not be the ring directory");
    }

    [Fact]
    public void RecordReachingTheRingThroughALink_RefusesStartup_OnLinux()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Symbolic links need no privilege on Linux only.");
        using var ring = new RingDirectory();
        DirectoryInfo elsewhere = Directory.CreateTempSubdirectory("ignixa-linked-record-");
        try
        {
            string inside = Directory.CreateDirectory(Path.Combine(ring.Path, "revocations")).FullName;
            File.WriteAllText(Path.Combine(inside, ContinuationRevocationRecord.MarkerFileName), "record");

            // configured -> elsewhere/link/revocations, with link -> the ring: lexically outside, really inside.
            string link = Path.Combine(elsewhere.FullName, "link");
            Directory.CreateSymbolicLink(link, ring.Path);
            Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
            {
                Shared(setup, ring);
                setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:RevocationsPath"] = Path.Combine(link, "revocations");
            })).Message.ShouldContain("RevocationsPath must not be the ring directory");
        }
        finally
        {
            elsewhere.Delete(recursive: true);
        }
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

    [Theory]
    [InlineData("readable-by-others")]
    [InlineData("symbolic-link")]
    public async Task EntryRefusedByTheFileRules_KeepsAFreshReplicaNotReady_OnLinux(string fault)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes and unprivileged symbolic links apply on Linux only.");
        using var ring = new RingDirectory();
        using var elsewhere = new RecordDirectory(provisioned: false);
        RevocationEntry entry = RevocationEntry.ForKey(Guid.NewGuid(), DateTimeOffset.UtcNow);
        string path = Path.Combine(ring.Record.Path, entry.FileName);
        if (fault == "symbolic-link")
        {
            string target = Path.Combine(elsewhere.Path, entry.FileName);
            await File.WriteAllBytesAsync(target, entry.Content.ToArray(), TestContext.Current.CancellationToken);
            File.CreateSymbolicLink(path, target);
        }
        else
        {
            WriteEntry(ring.Record, entry);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
        }

        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast);
        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Description?.Contains("revocation record entry", StringComparison.Ordinal) == true);
        health.Status.ShouldBe(HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain(fault == "symbolic-link" ? "symbolic link" : "readable by other users");

        File.Delete(path);
        await replica.WaitForReadinessAsync();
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
            File.Copy(ring.KeyFiles.Single(), Path.Combine(dataProtection.Path, Path.GetFileName(ring.KeyFiles.Single())));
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

    private static Guid KeyOf(string keyFile) => Guid.Parse(Path.GetFileNameWithoutExtension(keyFile)["key-".Length..]);

    private static void WriteEntry(RecordDirectory record, RevocationEntry entry) =>
        File.WriteAllBytes(Path.Combine(record.Path, entry.FileName), entry.Content.ToArray());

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
            File.Copy(key, Path.Combine(backup, Path.GetFileName(key)));
        }
    }

    // Puts the ring's files back to the backup's, as a restore would: each key file replaced whole, in one step, and every
    // file the backup lacks (the revocation) removed. Running replicas never see a ring without its keys.
    private static void RestoreKeys(string backup, string ring)
    {
        foreach (string key in Directory.GetFiles(backup, "key-*.xml"))
        {
            string staged = Path.Combine(ring, $"{Guid.NewGuid():N}.restoring");
            File.Copy(key, staged);
            File.Move(staged, Path.Combine(ring, Path.GetFileName(key)), overwrite: true);
        }

        foreach (string file in Directory.GetFiles(ring, "*.xml").Where(f => !File.Exists(Path.Combine(backup, Path.GetFileName(f)))))
        {
            File.Delete(file);
        }
    }

    private static Action Outage(RecordDirectory record, string kind)
    {
        if (kind == "marker-hidden")
        {
            string hidden = record.MarkerPath + ".hidden";
            File.Move(record.MarkerPath, hidden);
            return () => File.Move(hidden, record.MarkerPath);
        }

        record.MakeUnreadable();
        return record.Restore;
    }
}
