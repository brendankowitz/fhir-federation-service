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
/// The revocation record's one invariant (design §7.4.1, #134): once a replica has seen a revocation, in the ring or the
/// record, no later read, outage, partial read or restart with the record intact makes that key acceptable. In-process
/// knowledge only grows; what was seen is recorded, so a restarted replica knows it too.
/// </summary>
public sealed class ContinuationKeyRingRevocationInvariantTests
{
    public static TheoryData<string, string, string> Transitions()
    {
        var data = new TheoryData<string, string, string>();
        foreach (string ring in new[] { "ok", "down", "unmounted" })
        {
            foreach (string record in new[] { "ok", "down", "corrupt", "unmounted" })
            {
                foreach (string revocation in new[] { "key-revoked", "revoke-all", "absent-key-revoked" })
                {
                    data.Add(ring, record, revocation);
                }
            }
        }

        return data;
    }

    // Each row: a replica sees a revocation with everything up; the ring and the record then fail as the row says, and the
    // ring's files are restored to before the revocation during that outage; the replica restarts during the outage; then
    // everything recovers. The revoked key's link is never accepted at any of those steps, and once recovered it is 400.
    [Theory]
    [MemberData(nameof(Transitions))]
    public async Task ASeenRevocation_IsNeverAcceptedAgain(string ringState, string recordState, string revocation)
    {
        using var ring = new RingDirectory();
        SearchHost first = Replica(ring, timing: Fast);
        SearchHost? second = null;
        Action? endRing = null;
        Action? endRecord = null;
        try
        {
            Guid old = KeyOf(ring.KeyFiles.Single());
            string underOld = await FirstNextAsync(first);
            Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
            string underCurrent = await IssuedUnderAsync(first, current);
            Dictionary<string, byte[]> backup = ring.KeyFiles.ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);
            string[] beforeEvent = Directory.GetFiles(ring.Path, "*.xml");

            // The revocation, made on the share with everything up, and seen by the replica.
            switch (revocation)
            {
                case "key-revoked":
                    ring.Revoke(old);
                    break;
                case "revoke-all":
                    using (ServiceProvider writer = ring.Writer())
                    {
                        IKeyManager keys = writer.GetRequiredService<IKeyManager>();
                        keys.RevokeAllKeys(keys.GetAllKeys().Single(k => k.KeyId == old).CreationDate.AddTicks(1), "test");
                    }

                    break;
                default:
                    // The key file is gone (lost, or moved aside) when its revocation is written; a later restore brings
                    // the key back without the revocation.
                    SharedFiles.Delete(Path.Combine(ring.Path, $"key-{old:D}.xml"));
                    ring.Revoke(old);
                    break;
            }

            string[] eventFiles = [.. Directory.GetFiles(ring.Path, "*.xml").Except(beforeEvent)];
            await Until(async () => await Refused(first, underOld), "the replica sees the revocation");

            // And records it: a revocation seen but not yet recorded lives only in the running replica, so a restart before
            // the record can be written loses it (the documented capture window).
            await Until(
                () => Task.FromResult(revocation == "revoke-all" ? ring.Record.Entries.Any(e => Path.GetFileName(e).StartsWith("revoked-before-", StringComparison.Ordinal)) : File.Exists(ring.Record.EntryFor(old))),
                "the replica records the revocation");

            // The outage, and a restore of the ring's files to before the revocation during it. A check that started after
            // the revocation was recorded reports Healthy first, so the outage's not-Healthy below is the outage's.
            await HealthyAfterACheckAsync(first);
            endRing = Fail(ring, ringState);
            endRecord = Fail(ring.Record, recordState);
            if (endRing is not null || endRecord is not null)
            {
                await WaitForHealthAsync(first, h => h.Status != HealthStatus.Healthy);
            }

            foreach (string file in eventFiles)
            {
                SharedFiles.Delete(file);
            }

            foreach ((string name, byte[] content) in backup)
            {
                // Owner-only, as the ring wrote them: a key file the event removed comes back as a new file, which a plain
                // write would leave readable by others on Linux, and the replica would rightly refuse it as exposed.
                ring.WriteOwnerOnly(name, content);
            }

            await NeverAcceptedAsync(first, underOld, "running replica during the outage, after the restore");

            // A restart during the outage, with the record intact.
            first.Dispose();
            second = Replica(ring, waitForReadiness: false, timing: Fast);
            await NeverAcceptedAsync(second, underOld, "restarted replica during the outage");

            // Recovery.
            endRing?.Invoke();
            endRing = null;
            endRecord?.Invoke();
            endRecord = null;
            await WaitForHealthAsync(second, h => h.Status == HealthStatus.Healthy);
            await NeverAcceptedAsync(second, underOld, "after recovery");
            (await second.FollowAsync(underOld)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await second.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            endRing?.Invoke();
            endRecord?.Invoke();
            first.Dispose();
            second?.Dispose();
        }
    }

    // C1: the revocation file may go right after the key read (a restore). Its cause is told from that read itself, and a
    // revoked key counts as lasting unless a revoke-all dated beyond the clock explains it.
    [Fact]
    public async Task RevocationGoneBetweenTheKeyReadAndTheElementRead_StaysRefused()
    {
        using var ring = new RingDirectory();
        int armed = 0;
        string? revocationFile = null;
        void DeleteTheRevocation()
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                SharedFiles.Delete(revocationFile!);
            }
        }

        using var open = new ManualResetEventSlim(initialState: true);
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, afterCycleRead: DeleteTheRevocation));
        Guid old = KeyOf(ring.KeyFiles.Single());
        string underOld = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(replica, current);

        string[] before = Directory.GetFiles(ring.Path, "*.xml");
        ring.Revoke(old);
        revocationFile = Directory.GetFiles(ring.Path, "*.xml").Except(before).Single();
        Volatile.Write(ref armed, 1);
        await Until(() => Task.FromResult(Volatile.Read(ref armed) == 0), "a check reads the revoked key, then its revocation file goes");

        await NeverAcceptedAsync(replica, underOld, "after the revocation file went");
        await Until(() => Task.FromResult(ring.IsRevokedOnTheShare(old)), "the replica revokes the key on the share again");
        (await replica.FollowAsync(underOld)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    // Copilot on 2f2d22b, 1: a key the check's key read showed revoked is told apart (lasting, or only a mistaken future
    // revoke-all's) from that same read, never from a second read of the share, which could hang with the revocation not
    // yet published, or see a different ring. Here the ring changes right after the key read: the key's own revocation is
    // replaced by a revoke-all dated beyond the clock. The key was revoked for good; removing that revoke-all leaves it
    // refused, and recorded.
    [Fact]
    public async Task RevokedKey_IsJudgedFromTheKeyReadItself_NotFromALaterReadOfTheShare()
    {
        using var ring = new RingDirectory();
        const string Future = "revocation-future.xml";
        int armed = 0;
        string[] before = [];
        Guid old = Guid.Empty;
        void SwapTheRevocation(IReadOnlyCollection<IKey> keys)
        {
            if (keys.Any(k => k.KeyId == old && k.IsRevoked) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                foreach (string file in Directory.GetFiles(ring.Path, "*.xml").Except(before))
                {
                    SharedFiles.Delete(file);
                }

                ring.WriteOwnerOnly(Future, System.Text.Encoding.UTF8.GetBytes(
                    $"<revocation version=\"1\"><revocationDate>{System.Xml.XmlConvert.ToString(DateTimeOffset.UtcNow + TimeSpan.FromDays(1))}</revocationDate><key id=\"*\" /><reason>test</reason></revocation>"));
            }
        }

        using var open = new ManualResetEventSlim(initialState: true);
        using SearchHost replica = Replica(ring, timing: Fast, configureServices: GateKeyReads(open, afterCycleKeys: SwapTheRevocation));
        old = KeyOf(ring.KeyFiles.Single());
        string underOld = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);

        before = Directory.GetFiles(ring.Path, "*.xml");
        Volatile.Write(ref armed, 1);
        ring.Revoke(old);
        await Until(() => Task.FromResult(Volatile.Read(ref armed) == 0), "a check reads the revoked key, then the ring changes");
        await Until(async () => await Refused(replica, underOld), "the key the check read as revoked is refused");

        SharedFiles.Delete(Path.Combine(ring.Path, Future));
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
        await NeverAcceptedAsync(replica, underOld, "after the mistaken revoke-all is removed");
        (await replica.FollowAsync(underOld)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await Until(() => Task.FromResult(File.Exists(ring.Record.EntryFor(old))), "the revocation is recorded");
    }

    // C2: an entry whose name can't be read keeps the gate closed until a complete, clean read of the record; an outage
    // in between proves nothing.
    [Fact]
    public async Task UnreadableEntryName_KeepsTheGateClosedThroughARecordOutage()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        string issued = await FirstNextAsync(replica);
        string bad = Path.Combine(ring.Record.Path, "revoked-zz.json");
        SharedFiles.WriteAllText(bad, "?");
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);

        Action end = Fail(ring.Record, "down")!;
        try
        {
            await WaitForHealthAsync(replica, h => h.Description?.Contains("revoked-zz.json", StringComparison.Ordinal) == true);
            for (int sample = 0; sample < 10; sample++)
            {
                (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
                ShouldBeOutcome(await replica.FollowAsync(issued), HttpStatusCode.ServiceUnavailable, "transient");
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            end();
        }

        (await KeyRingHealthAsync(replica)).Status.ShouldBe(HealthStatus.Unhealthy);
        SharedFiles.Delete(bad);
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
        (await replica.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // Round r2, 2 (Copilot): a revoke-all dated a little ahead, within the clock skew window, counts as now and is remembered.
    // Every key created before its date would be revoked at once, so no key is created until it passes, even once it is
    // gone from the ring and couldn't be recorded (the record down).
    [Fact]
    public async Task RememberedRevokeAllWithinTheSkewWindow_BlocksKeyCreationUntilItPasses_AfterItIsGoneFromTheRing()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        await FirstNextAsync(replica);
        ring.Record.MakeUnreadable();
        try
        {
            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
            string[] before = Directory.GetFiles(ring.Path, "*.xml");
            DateTimeOffset cutoff = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
            using (ServiceProvider writer = ring.Writer())
            {
                writer.GetRequiredService<IKeyManager>().RevokeAllKeys(cutoff, "test");
            }

            string revokeAll = Directory.GetFiles(ring.Path, "*.xml").Except(before).Single();
            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy && h.Description?.Contains("no key is created until it passes", StringComparison.Ordinal) == true);
            SharedFiles.Delete(revokeAll);

            // Gone from the ring, never recorded: the replica keeps retrying (every 100 ms here) and creates nothing.
            while (DateTimeOffset.UtcNow < cutoff - TimeSpan.FromSeconds(1))
            {
                ring.KeyFiles.Length.ShouldBe(1, "no key is created while a remembered revoke-all is dated after the clock");
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }

            HealthCheckResult blocked = await KeyRingHealthAsync(replica);
            blocked.Status.ShouldBe(HealthStatus.Unhealthy);
            blocked.Description.ShouldNotBeNull().ShouldContain("no key is created until it passes");

            // Once it passes, a key is created, and it isn't revoked.
            await replica.WaitForReadinessAsync();
            ring.KeyFiles.Length.ShouldBe(2);
            (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            ring.Record.Restore();
        }
    }

    // r3 audit: the ring read is all-or-nothing for Data Protection (a file that can't be read, or a revocation it can't
    // parse, fails the whole read), but a revocation that read did find is refused at once, and recorded, even though the
    // check fails: a peer's revocation must not wait behind another file in the ring.
    [Theory]
    [InlineData("file-not-xml")]
    [InlineData("malformed-revocation")]
    [InlineData("revoke-all-out-of-range")]
    public async Task RevocationFoundByARingReadThatFails_IsRefusedAtOnce_AndRecorded(string bad)
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid old = KeyOf(ring.KeyFiles.Single());
        string underOld = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);

        // Named to sort first on a file system that lists in name order. Windows (NTFS) lists in name order, so there the bad
        // file is always read first and a read that gives up there reads nothing else: the test is deterministic on Windows.
        // Elsewhere the order may vary, and the test then passes either way.
        const string Bad = "revocation-0.xml";
        ring.WriteOwnerOnly(Bad, bad switch
        {
            "file-not-xml" => "not xml"u8,
            "malformed-revocation" => "<revocation version=\"1\"><revocationDate>not a date</revocationDate></revocation>"u8,

            // An offset beyond +14:00 parses as XML but its date throws ArgumentOutOfRangeException, not FormatException.
            _ => "<revocation version=\"1\"><revocationDate>2026-01-01T00:00:00+15:00</revocationDate><key id=\"*\" /><reason>test</reason></revocation>"u8,
        });
        await WaitForHealthAsync(replica, h => h.Description?.Contains("can't be read", StringComparison.Ordinal) == true);

        ring.Revoke(old);
        await Until(async () => await Refused(replica, underOld), "the peer's revocation is refused while the ring's read fails");
        await Until(() => Task.FromResult(File.Exists(ring.Record.EntryFor(old))), "the revocation is recorded");
        (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);

        SharedFiles.Delete(Path.Combine(ring.Path, Bad));
        await HealthyAfterACheckAsync(replica);
        await NeverAcceptedAsync(replica, underOld, "once the ring reads whole again");
        (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // C3: a revoke-all a peer records is applied at once, from the creation dates the last ring read showed, even while
    // the ring can't be read.
    [Fact]
    public async Task RevokeAllRecordedByAPeerDuringARingOutage_IsAppliedAtOnce()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid old = KeyOf(ring.KeyFiles.Single());
        string underOld = await FirstNextAsync(replica);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underCurrent = await IssuedUnderAsync(replica, current);
        await CaughtUpAsync(replica);
        (await replica.FollowAsync(underOld)).StatusCode.ShouldBe(HttpStatusCode.OK);
        DateTimeOffset created;
        using (ServiceProvider reader = ring.Writer())
        {
            created = reader.GetRequiredService<IKeyManager>().GetAllKeys().Single(k => k.KeyId == old).CreationDate;
        }

        Action end = Fail(ring, "unmounted")!;
        try
        {
            await WaitForHealthAsync(replica, h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true);
            SharedFiles.WriteAllBytes(
                Path.Combine(ring.Record.Path, RevocationEntry.ForBefore(created.AddTicks(1), DateTimeOffset.UtcNow).FileName),
                RevocationEntry.ForBefore(created.AddTicks(1), DateTimeOffset.UtcNow).Content.ToArray());

            await Until(async () => await Refused(replica, underOld), "the peer's revoke-all is refused while the ring can't be read");
            (await replica.FollowAsync(underCurrent)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            end();
        }
    }

    // C12: a key the record now revokes may be the one Data Protection serves; no link can be issued under it, so the
    // replica isn't ready, even if the ring can't be read to replace it.
    [Fact]
    public async Task ServingKeyRecordedAsRevokedDuringARingOutage_IsNotReady()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid current = KeyOf(ring.KeyFiles.Single());
        string issued = await FirstNextAsync(replica);

        Action end = Fail(ring, "down")!;
        try
        {
            await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded);
            SharedFiles.WriteAllBytes(
                Path.Combine(ring.Record.Path, RevocationEntry.ForKey(current, DateTimeOffset.UtcNow).FileName),
                RevocationEntry.ForKey(current, DateTimeOffset.UtcNow).Content.ToArray());

            HealthCheckResult health = await WaitForHealthAsync(
                replica, h => h.Status == HealthStatus.Unhealthy && h.Description?.Contains("Data Protection serves key", StringComparison.Ordinal) == true);
            health.Description.ShouldNotBeNull().ShouldContain(ContinuationRevocationRecord.Setting);
            (await replica.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            ShouldBeOutcome(await replica.GetAsync(PagedQuery), HttpStatusCode.ServiceUnavailable, "transient");
        }
        finally
        {
            end();
        }

        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy, seconds: 180);
        (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // C6: a ring that isn't provisioned (an empty mountpoint) can't show what it holds; the record isn't placed, nor used,
    // until it is, and a record that turns out to be inside the mounted ring closes the gate.
    [Fact]
    public async Task RecordPlacedOnlyOnceTheRingIsMounted_IsRefusedWhenItIsInsideIt()
    {
        using var ring = new RingDirectory();
        DirectoryInfo parent = Directory.CreateTempSubdirectory("ignixa-mountpoint-");
        try
        {
            string inside = Directory.CreateDirectory(Path.Combine(ring.Path, "revocations")).FullName;
            SharedFiles.WriteAllText(Path.Combine(inside, ContinuationRevocationRecord.MarkerFileName), Guid.NewGuid().ToString());
            string empty = Directory.CreateDirectory(Path.Combine(parent.FullName, "empty")).FullName;
            string mountpoint = Path.Combine(parent.FullName, "ring");
            CreateDirectoryLink(mountpoint, empty);
            using SearchHost replica = SearchHost.Start(setup =>
            {
                setup.WaitForReadiness = false;
                Shared(setup, ring);
                setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:Path"] = mountpoint;
                setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:RevocationsPath"] = inside;
                setup.ConfigureServices = services => services.AddSingleton(Fast);
            });
            await WaitForHealthAsync(replica, h => h.Description?.Contains(ContinuationKeyRingRepository.MarkerFileName, StringComparison.Ordinal) == true);

            // The share is mounted: the ring is the real one, and the record is inside it.
            Directory.Delete(mountpoint);
            CreateDirectoryLink(mountpoint, ring.Path);

            HealthCheckResult health = await WaitForHealthAsync(
                replica, h => h.Description?.Contains("RevocationsPath must not be the ring directory", StringComparison.Ordinal) == true);
            health.Status.ShouldBe(HealthStatus.Unhealthy);
            (await replica.GetAsync(PagedQuery)).StatusCode.ShouldNotBe(HttpStatusCode.OK);
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    // C7: containment is proved on the paths, however deep the record sits; the marker search is only for aliases.
    [Fact]
    public void RecordDeepInsideTheRing_RefusesStartup()
    {
        using var ring = new RingDirectory();
        string deep = Directory.CreateDirectory(Path.Combine([ring.Path, .. Enumerable.Range(0, 12).Select(i => $"d{i}")])).FullName;
        SharedFiles.WriteAllText(Path.Combine(deep, ContinuationRevocationRecord.MarkerFileName), Guid.NewGuid().ToString());

        Should.Throw<InvalidOperationException>(() => SearchHost.Start(setup =>
        {
            Shared(setup, ring);
            setup.Settings[$"{ContinuationKeyRingSettings.SectionName}:RevocationsPath"] = deep;
        })).Message.ShouldContain("RevocationsPath must not be the ring directory");
    }

    // C8: every file that starts like an entry is one; a wrong extension is a name that can't be read.
    [Fact]
    public async Task EntryWithAnotherExtension_ClosesTheGate()
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        string issued = await FirstNextAsync(replica);
        string name = $"revoked-{Guid.NewGuid():N}.jsn";
        SharedFiles.WriteAllText(Path.Combine(ring.Record.Path, name), "{}");

        HealthCheckResult health = await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Unhealthy);
        health.Description.ShouldNotBeNull().ShouldContain(name);
        ShouldBeOutcome(await replica.FollowAsync(issued), HttpStatusCode.ServiceUnavailable, "transient");

        SharedFiles.Delete(Path.Combine(ring.Record.Path, name));
        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Healthy);
    }

    // C9: content that can't be decoded is damaged content, honoured from the name; the checks go on reading the ring.
    [Theory]
    [InlineData("lone-surrogate")]
    [InlineData("invalid-utf8")]
    public async Task EntryWhoseContentCantBeDecoded_IsHonouredFromItsName_AndTheRingIsStillRead(string damage)
    {
        using var ring = new RingDirectory();
        using SearchHost replica = Replica(ring, timing: Fast);
        Guid first = KeyOf(ring.KeyFiles.Single());
        string underFirst = await FirstNextAsync(replica);
        Guid second = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        string underSecond = await IssuedUnderAsync(replica, second);
        Guid current = ring.CreateKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + TimeSpan.FromDays(90)).KeyId;
        await IssuedUnderAsync(replica, current);

        byte[] content = damage == "lone-surrogate"
            ? "{\"v\":1,\"key\":\"\\ud800\",\"seen\":\"2026-12-28T00:00:00.0000000Z\"}"u8.ToArray()
            : [.. "{\"v\":1,\"key\":\""u8, 0xC3, 0x28, .. "\",\"seen\":\"2026-12-28T00:00:00.0000000Z\"}"u8];
        string name = $"revoked-{first:N}.json";
        SharedFiles.WriteAllBytes(Path.Combine(ring.Record.Path, name), content);

        await WaitForHealthAsync(replica, h => h.Status == HealthStatus.Degraded && h.Description?.Contains(name, StringComparison.Ordinal) == true);
        await Until(async () => await Refused(replica, underFirst), "the key the name gives is refused");

        // Checks still reach the ring: a revocation made there now is seen.
        ring.Revoke(second);
        await Until(async () => await Refused(replica, underSecond), "a later ring revocation is seen");
    }

    // C10: a key created while a revoke-all is dated after the clock would be revoked at once; no successor either.
    [Fact]
    public async Task SuccessorDueWhileARevokeAllIsDatedAfterTheClock_IsNotCreated()
    {
        using var ring = new RingDirectory();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Created by a replica whose clock runs 3 minutes ahead (within the skew), and due for a successor.
        Guid ahead = ring.CreateKey(now - TimeSpan.FromDays(1), now + TimeSpan.FromDays(1)).KeyId;
        string file = Path.Combine(ring.Path, $"key-{ahead:D}.xml");
        var key = System.Xml.Linq.XDocument.Load(file);
        key.Root!.Element("creationDate")!.Value = System.Xml.XmlConvert.ToString(now + TimeSpan.FromMinutes(3));
        SharedFiles.Save(key, file);
        using (ServiceProvider writer = ring.Writer())
        {
            writer.GetRequiredService<IKeyManager>().RevokeAllKeys(now + TimeSpan.FromMinutes(2), "test");
        }

        using SearchHost replica = Replica(ring, waitForReadiness: false, timing: Fast);
        await WaitForHealthAsync(replica, h => h.Description?.Contains("after this replica's clock", StringComparison.Ordinal) == true);
        for (int check = 0; check < 10; check++)
        {
            ring.KeyFiles.Length.ShouldBe(1);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    // C14: the cached service answers every closed-gate operation as retryable, never as invalid or a server error.
    [Fact]
    public async Task CachedServiceWithAClosedGate_AnswersKeysUnavailableForEveryOperation()
    {
        using var rig = new CachedContinuationRig();
        var gate = new ContinuationKeyGate(rig.Ring.CreateProvider());
        var open = new KeyRingState(DateTimeOffset.UtcNow + TimeSpan.FromHours(1), null, KeyRingOutcome.Checked, null, [], RevocationRecordState.NotConfigured);
        var closed = new KeyRingState(null, null, KeyRingOutcome.NoUsableKey, "No usable key.", [], RevocationRecordState.NotConfigured);
        gate.Publish(open);
        ContinuationTokenService service = rig.Service(provider: gate);
        string inline = (await service.IssueAsync(ContinuationTestKit.Caller(), ContinuationTestKit.Dependencies(), ContinuationTestKit.Snapshot(16), CachedContinuationRig.Ct)).ShouldBeIssued();
        (string reference, _) = await rig.IssueCachedAsync(service);
        RedeemedContinuation fromInline = (await rig.RedeemAsync(service, inline)).ShouldBeRedeemed();
        RedeemedContinuation fromReference = (await rig.RedeemAsync(service, reference)).ShouldBeRedeemed();

        gate.Publish(closed);
        (await service.IssueAsync(ContinuationTestKit.Caller(), ContinuationTestKit.Dependencies(), ContinuationTestKit.Snapshot(16), CachedContinuationRig.Ct))
            .ShouldBeRefused(ContinuationIssuanceOutcome.KeysUnavailable);
        (await service.IssueAsync(ContinuationTestKit.Caller(), ContinuationTestKit.Dependencies(), ContinuationTestKit.Snapshot(CachedContinuationRig.CachedSnapshotLength), CachedContinuationRig.Ct))
            .ShouldBeRefused(ContinuationIssuanceOutcome.KeysUnavailable);
        (await service.IssueSuccessorAsync(fromInline, ContinuationTestKit.Snapshot(16), CachedContinuationRig.Ct)).ShouldBeRefused(ContinuationIssuanceOutcome.KeysUnavailable);
        (await service.IssueSuccessorAsync(fromReference, ContinuationTestKit.Snapshot(CachedContinuationRig.CachedSnapshotLength), CachedContinuationRig.Ct))
            .ShouldBeRefused(ContinuationIssuanceOutcome.KeysUnavailable);
        (await rig.RedeemAsync(service, inline)).ShouldBeRejected(ContinuationRedemptionOutcome.KeysUnavailable);
        (await rig.RedeemAsync(service, reference)).ShouldBeRejected(ContinuationRedemptionOutcome.KeysUnavailable);

        // The reference opens, then the gate closes before the stored value is opened.
        gate.Publish(open);
        rig.Store.BeforeApply = (operation, _) =>
        {
            if (operation == ContractContinuationCache.Operation.Get)
            {
                gate.Publish(closed);
            }

            return Task.CompletedTask;
        };
        (await rig.RedeemAsync(service, reference)).ShouldBeRejected(ContinuationRedemptionOutcome.KeysUnavailable);
    }

    private static Guid KeyOf(string keyFile) => Guid.Parse(Path.GetFileNameWithoutExtension(keyFile)["key-".Length..]);

    private static async Task<bool> Refused(SearchHost replica, string link) =>
        (await replica.FollowAsync(link)).StatusCode == HttpStatusCode.BadRequest;

    private static async Task NeverAcceptedAsync(SearchHost replica, string link, string when)
    {
        for (int sample = 0; sample < 5; sample++)
        {
            (await replica.FollowAsync(link)).StatusCode.ShouldNotBe(HttpStatusCode.OK, when);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private static async Task Until(Func<Task<bool>> condition, string what, int seconds = 30)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(seconds));
        while (!await condition())
        {
            guard.IsCancellationRequested.ShouldBeFalse($"timed out waiting until {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    // Puts a directory into the state a row names; returns how to undo it, or null for "ok".
    private static Action? Fail(TemporaryDirectory directory, string state)
    {
        string marker = directory is RingDirectory ring ? ring.MarkerPath : ((RecordDirectory)directory).MarkerPath;
        switch (state)
        {
            case "down":
                directory.DenyListing();
                return directory.Restore;
            case "unmounted":
                string hidden = marker + ".hidden";
                SharedFiles.Move(marker, hidden);
                return () => SharedFiles.Move(hidden, marker);
            case "corrupt":
                string bad = Path.Combine(directory.Path, "revoked-zz.json");
                SharedFiles.WriteAllText(bad, "?");
                return () => SharedFiles.Delete(bad);
            default:
                return null;
        }
    }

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
}
