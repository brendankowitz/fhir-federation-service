using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Xml;
using System.Xml.Linq;
using Ignixa.Federation.Api.Continuations;
using Ignixa.Federation.Tests.Integration.Continuations;
using Ignixa.Federation.Tests.Integration.Search;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using static Ignixa.Federation.Tests.Integration.Continuations.KeyRingRig;
using static Ignixa.Federation.Tests.Integration.Drills.DrillChecks;

namespace Ignixa.Federation.Tests.Integration.Drills;

/// <summary>
/// Drill A3b: the shared continuation key ring (<c>Federation:KeyRing:Path</c> with its marker, keys encrypted to a
/// certificate) is rotated, revoked, backed up, lost and restored. The ring is the one piece of gateway state that needs a
/// backup: a continuation link is only as recoverable as the key it was protected under.
/// </summary>
[Collection(nameof(DrillIsolation))]
public sealed class KeyRingRotationDrill
{
    private const string Drill = "A3b continuation key-ring rotation and backup";
    private const string RingCheck = ContinuationKeyRing.HealthCheckName;

    private const string BackupSecurity =
        "Whoever can read the backup (the key files and the certificate's private key) can forge continuation links for any "
        + "caller, and read their contents; store it as a secret, apart from the certificate's private key where possible.";

    [Fact]
    public async Task Rotation_KeepsOldLinksWhileRetained_RevocationRefusesThem_AndABackupRestoresThem()
    {
        using var certificate = new CertificateFile(TestCertificate.Create());
        using X509Certificate2 writerCertificate = certificate.Load();
        using var ring = new RingDirectory();
        using var backup = new RingDirectory(provisioned: false);
        using SearchHost first = Replica(ring, certificate, timing: Fast);
        using SearchHost second = Replica(ring, certificate, timing: Fast);
        Guid oldKey = KeyOf(ring.KeyFiles.ShouldHaveSingleItem());
        string oldLink = await FirstNextAsync(first);
        KeyIdOf(oldLink).ShouldBe(oldKey);

        var log = new DrillLog(Drill, "rotate then revoke");
        log.Note("No alert fires for a planned rotation; detection is each replica issuing under the successor.");
        Guid successor;
        string successorLink;
        using (log.Phase(DrillPhase.Detect, "a successor key is written to the share as a peer would; both replicas issue under it"))
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            successor = ring.CreateKey(now, now + TimeSpan.FromDays(90), writerCertificate).KeyId;
            successorLink = await IssuedUnderAsync(first, successor);
            await IssuedUnderAsync(second, successor);
        }

        using (log.Phase(DrillPhase.Impact, "while the old key is retained and not revoked, its links redeem on both replicas"))
        {
            (await first.FollowAsync(oldLink)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await second.FollowAsync(oldLink)).StatusCode.ShouldBe(HttpStatusCode.OK);
            await ShouldRedeemEachOthersLinksAsync([first, second]);
        }

        // The operator's backup: the key files and the marker, taken before the revocation.
        Backup(ring, backup);
        backup.KeyFiles.Length.ShouldBe(2);
        TimeSpan revoked;
        using (log.Phase(DrillPhase.Recover, "the old key is revoked on the share; its links are refused on both replicas"))
        {
            using (ServiceProvider writer = ring.Writer(writerCertificate))
            {
                writer.GetRequiredService<IKeyManager>().RevokeKey(oldKey, "drill");
            }

            revoked = await UntilAsync(
                async () => (await first.FollowAsync(oldLink)).StatusCode == HttpStatusCode.BadRequest
                    && (await second.FollowAsync(oldLink)).StatusCode == HttpStatusCode.BadRequest,
                "both replicas refuse the revoked key's link");
        }

        log.Measure("revocation_written_to_refused_on_both_replicas", revoked);
        log.Note("The ring's check cycle here runs every 100 ms (KeyRingRig.Fast); the shipped cycle is slower, so production takes up to one of its cycles.");
        using (log.Phase(DrillPhase.Verify, "the revoked key's links are 400 invalid; the successor's links redeem on both replicas; both ready"))
        {
            ShouldBeOutcome(await first.FollowAsync(oldLink), HttpStatusCode.BadRequest, "invalid");
            ShouldBeOutcome(await second.FollowAsync(oldLink), HttpStatusCode.BadRequest, "invalid");
            (await second.FollowAsync(successorLink)).StatusCode.ShouldBe(HttpStatusCode.OK);
            await ShouldRedeemEachOthersLinksAsync([first, second]);
            (await CheckAsync(first, RingCheck)).ShouldBe(HealthStatus.Healthy);
            (await CheckAsync(second, RingCheck)).ShouldBe(HealthStatus.Healthy);
        }

        // The revocation record, kept outside the ring's backups, holds the revocation before the ring is restored.
        await UntilExistsAsync(ring.Record.EntryFor(oldKey));
        await RestoreFromBackupAsync(backup, ring.Record, certificate, oldKey, oldLink, successorLink, [first, second]);
    }

    [Fact]
    public async Task LostOrPartlyRestoredRing_RefusesLinksUnderMissingKeys_AndNewSearchesWork()
    {
        using var certificate = new CertificateFile(TestCertificate.Create());
        using X509Certificate2 writerCertificate = certificate.Load();
        using var ring = new RingDirectory();
        using SearchHost live = Replica(ring, certificate, timing: Fast);
        string olderFile = ring.KeyFiles.ShouldHaveSingleItem();
        Guid older = KeyOf(olderFile);
        string olderLink = await FirstNextAsync(live);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Guid newer = ring.CreateKey(now, now + TimeSpan.FromDays(90), writerCertificate).KeyId;
        string newerLink = await IssuedUnderAsync(live, newer);

        var log = new DrillLog(Drill, "lost ring");
        using (var lost = new RingDirectory())
        {
            await NewRingServesAsync(log, lost, certificate, "a replica starts on an empty provisioned ring (the share was lost, no backup)", [olderLink, newerLink], []);
            lost.KeyFiles.Length.ShouldBe(1);
        }

        log.Note("RPO without a backup: every outstanding continuation link; callers restart their searches.");

        log = new DrillLog(Drill, "restored ring missing a key");
        using (var restored = new RingDirectory(provisioned: false))
        {
            SharedFiles.Copy(ring.MarkerPath, restored.MarkerPath);
            SharedFiles.Copy(olderFile, Path.Combine(restored.Path, Path.GetFileName(olderFile)));
            await NewRingServesAsync(log, restored, certificate, "a replica starts on a restore that holds the older key but not the newer", [newerLink], [olderLink]);
            restored.KeyFiles.Length.ShouldBe(1, "the older key is still within its lifetime, so the replica uses it and creates none");
        }

        log = new DrillLog(Drill, "restored ring holding only an expired key");
        using (var restored = new RingDirectory(provisioned: false))
        {
            SharedFiles.Copy(ring.MarkerPath, restored.MarkerPath);
            string expired = Path.Combine(restored.Path, Path.GetFileName(olderFile));
            SharedFiles.Copy(olderFile, expired);
            Expire(expired);
            await NewRingServesAsync(log, restored, certificate, "a replica starts on a restore whose only key has since expired", [newerLink], [olderLink]);
            restored.KeyFiles.Length.ShouldBe(2, "the replica creates a usable key under the ring's lock");
            log.Note("A link protected under a key that has expired still redeems while its own continuation deadline holds: "
                + "Data Protection unprotects with expired keys; only revocation or removal refuses them.");
        }

        log.Note(BackupSecurity);
        KeyIdOf(olderLink).ShouldBe(older);
    }

    // A fresh replica on the backup, sharing the live ring's revocation record, redeems the links the backup's keys
    // protected, except a key revoked on the live ring after the backup was taken; one without the backup's certificate
    // redeems none.
    private static async Task RestoreFromBackupAsync(
        RingDirectory backup, RecordDirectory record, CertificateFile certificate, Guid oldKey, string oldLink, string successorLink, SearchHost[] live)
    {
        var log = new DrillLog(Drill, "restore from backup");
        using var restored = new RingDirectory(provisioned: false);
        SearchHost replica;
        TimeSpan ready;
        using (log.Phase(DrillPhase.Detect, "the ring is restored from the backup (keys and marker), the revocation record is left as it is, and a fresh replica starts on them"))
        {
            Copy(backup.Path, restored.Path);
            long started = Stopwatch.GetTimestamp();
            replica = Replica(restored, certificate, timing: Fast, record: record);
            ready = Stopwatch.GetElapsedTime(started);
        }

        log.Measure("fresh_replica_start_to_ready_on_restored_ring", ready);
        using (replica)
        {
            using (log.Phase(DrillPhase.Impact, "links protected under the backup's keys redeem on the restored replica"))
            {
                (await replica.FollowAsync(successorLink)).StatusCode.ShouldBe(HttpStatusCode.OK);

                // The backup predates the revocation, but the record doesn't: the key stays refused, and is revoked on the
                // restored share again.
                ShouldBeOutcome(await replica.FollowAsync(oldLink), HttpStatusCode.BadRequest, "invalid");
                await UntilAsync(
                    () => Task.FromResult(IsRevoked(restored, certificate, oldKey)),
                    "the restored replica revokes the recorded key on the restored share again");
                restored.KeyFiles.Length.ShouldBe(2, "the restored keys are used as they are; no key is created");
            }

            log.Note("A ring restored from a backup taken before a revocation doesn't reinstate the revoked key while the revocation record is kept outside the ring's backups. "
                + "Still repeat every revocation made since the backup: one made and rolled back before any replica's next check is never recorded.");
            using (log.Phase(DrillPhase.Recover, "the restored replica's own links redeem on the live replicas, and theirs on it"))
            {
                string issued = await FirstNextAsync(replica);
                KeyIdOf(issued).ShouldBe(KeyIdOf(successorLink));
                foreach (SearchHost peer in live)
                {
                    (await peer.FollowAsync(issued)).StatusCode.ShouldBe(HttpStatusCode.OK);
                    (await replica.FollowAsync(await FirstNextAsync(peer))).StatusCode.ShouldBe(HttpStatusCode.OK);
                }
            }
        }

        using (log.Phase(DrillPhase.Verify, "the same keys without the backup's certificate are a lost ring: old links are 400, a new key serves"))
        {
            using var foreign = new CertificateFile(TestCertificate.Create());
            using var withoutCertificate = new RingDirectory(provisioned: false);
            Copy(backup.Path, withoutCertificate.Path);
            using SearchHost stranger = Replica(withoutCertificate, foreign, timing: Fast);
            ShouldBeOutcome(await stranger.FollowAsync(successorLink), HttpStatusCode.BadRequest, "invalid");
            ShouldBeOutcome(await stranger.FollowAsync(oldLink), HttpStatusCode.BadRequest, "invalid");
            withoutCertificate.KeyFiles.Length.ShouldBe(3, "the undecryptable keys stay; one new key is created");
            (await stranger.FollowAsync(await FirstNextAsync(stranger))).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        log.Note("Back up the ring directory (key files and marker) and the certificate with its private key; neither restores anything without the other.");
        log.Note(BackupSecurity);
    }

    // Starts a replica on the given ring and shows the operator's view: ready, refused links, redeemed links, new searches.
    private static async Task NewRingServesAsync(
        DrillLog log, RingDirectory ring, CertificateFile certificate, string what, string[] refused, string[] redeemed)
    {
        SearchHost replica;
        TimeSpan ready;
        using (log.Phase(DrillPhase.Detect, what + "; it reports ready once it holds a usable key"))
        {
            long started = Stopwatch.GetTimestamp();
            replica = Replica(ring, certificate, timing: Fast);
            ready = Stopwatch.GetElapsedTime(started);
        }

        log.Measure("replica_start_to_ready", ready);
        using (replica)
        {
            using (log.Phase(DrillPhase.Impact, $"{refused.Length} outstanding link(s) under keys the ring lacks are 400 invalid"))
            {
                foreach (string link in refused)
                {
                    ShouldBeOutcome(await replica.FollowAsync(link), HttpStatusCode.BadRequest, "invalid");
                }
            }

            using (log.Phase(DrillPhase.Recover, $"callers restart their searches; {redeemed.Length} link(s) under keys the ring holds still redeem"))
            {
                foreach (string link in redeemed)
                {
                    (await replica.FollowAsync(link)).StatusCode.ShouldBe(HttpStatusCode.OK);
                }

                (await replica.FollowAsync(await FirstNextAsync(replica))).StatusCode.ShouldBe(HttpStatusCode.OK);
            }

            using (log.Phase(DrillPhase.Verify, "the key-ring check is healthy and /health/ready is 200"))
            {
                (await CheckAsync(replica, RingCheck)).ShouldBe(HealthStatus.Healthy);
                (await ReadyAsync(replica)).ShouldBe(HttpStatusCode.OK);
            }
        }
    }

    private static Guid KeyOf(string keyFile) => Guid.Parse(Path.GetFileNameWithoutExtension(keyFile)["key-".Length..]);

    private static bool IsRevoked(RingDirectory ring, CertificateFile certificate, Guid key)
    {
        using X509Certificate2 decrypting = certificate.Load();
        using ServiceProvider reader = ring.Writer(decrypting);
        return reader.GetRequiredService<IKeyManager>().GetAllKeys().Single(k => k.KeyId == key).IsRevoked;
    }

    private static void Backup(RingDirectory ring, RingDirectory backup)
    {
        SharedFiles.Copy(ring.MarkerPath, backup.MarkerPath);
        foreach (string key in ring.KeyFiles)
        {
            SharedFiles.Copy(key, Path.Combine(backup.Path, Path.GetFileName(key)));
        }
    }

    private static void Copy(string from, string to)
    {
        foreach (string file in Directory.GetFiles(from))
        {
            SharedFiles.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }
    }

    // Moves a key's lifetime into the past, as an old backup's key would be by the time it is restored.
    private static void Expire(string keyFile)
    {
        XDocument key = XDocument.Load(keyFile);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        key.Root!.Element("creationDate")!.Value = XmlConvert.ToString(now - TimeSpan.FromDays(100));
        key.Root.Element("activationDate")!.Value = XmlConvert.ToString(now - TimeSpan.FromDays(100));
        key.Root.Element("expirationDate")!.Value = XmlConvert.ToString(now - TimeSpan.FromDays(10));
        SharedFiles.Save(key, keyFile);
    }
}
