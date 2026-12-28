using System.Data;
using System.Globalization;
using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Ledger;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Placement.Sql.Units;
using Microsoft.Data.SqlClient;

namespace Ignixa.Federation.Placement.Sql.Catalog;

/// <summary>
/// The SQL Server placement catalog over <c>[placement]</c>: assignments, exact identity rows, create pairs and the
/// committed catalog version base. Units come from <see cref="SqlPlacementUnits"/>; every mutation is enlisted in one.
/// </summary>
/// <remarks>
/// <para>
/// <b>Reads.</b> Each read is one data statement, then the settlement barrier. Enlisted, both read under
/// <c>READCOMMITTEDLOCK</c>, so every row is latest-committed (plus the unit's own changes); the rows a mutation decides
/// from are under the unit's K, so they cannot change under it. Standalone, it runs in a short read transaction holding
/// shared F only, each statement one snapshot with no lock hint, so it never waits behind another unit's uncommitted
/// rows. Either way the barrier checks pending membership for every key it decided on (R6.1): each input key, whether or
/// not a row is there, and every row it consumed, inside K or not. It re-derives every keyed id from the row's own values
/// before trusting it (<see cref="CatalogRules"/>). A name is read by a <c>PK_Identity</c> seek on the keyed id derived
/// from it; there is no name index.
/// </para>
/// <para>
/// <b>Mutations.</b> Every outcome is decided from the locked read before anything is written. A decided loss (a claim
/// whose key is already assigned) writes and records nothing. Only once the catalog has decided to write does it call
/// <see cref="SqlPlacementUnitOfWork.RecordEffectiveChange"/> and register the write's chain records
/// (<see cref="SqlPlacementUnitOfWork.RecordChange"/>), then write (R6.2). Each write is decided by the keys of the rows
/// its <c>OUTPUT</c> returns, never by a row count. From then on any failure dooms the unit: an exception, cancellation,
/// or an <c>OUTPUT</c> other than exactly the rows the write must produce. The failing call raises the exception the
/// caller sees (a 503 for an inconsistent write or a store failure); a doomed unit's commit is refused as
/// <see cref="InvalidOperationException"/>. Any other
/// failed operation dooms its unit too, conflicts included. A write that succeeds leaves the unit usable, but under C1
/// its commit refuses with a payload-free 503: an effective catalog change needs a catalog version range in its seal,
/// which A3.3c allocates.
/// </para>
/// <para>
/// <b>Unverified pins (R4).</b> <see cref="RoutingSnapshot.RegistryVersion"/> is the configured registry's and
/// <see cref="RoutingSnapshot.PolicyVersion"/> the configured policy version; <see cref="RoutingSnapshot.Generation"/>
/// is 1. Nothing verifies them against the store until A3.4's write gate.
/// </para>
/// <para>
/// Every refusal of stored data, and every store failure, is the payload-free <see cref="PlacementUnavailableException"/>:
/// SQL errors can quote key values. A store failure is a <see cref="SqlException"/>, any other failure of SqlClient's own
/// I/O (its <see cref="InvalidOperationException"/> for a broken connection, say), or a cancellation the caller did not
/// ask for; the caller's own cancellation stays an <see cref="OperationCanceledException"/>. In a unit it also dooms the
/// unit, and the unit's own refusal of a call (<see cref="InvalidOperationException"/> once it is no longer usable)
/// passes through as itself. Thread-safe; a standalone read opens its own connection, and an enlisted operation
/// runs on its unit's.
/// </para>
/// </remarks>
internal sealed class SqlPlacementCatalog : IPlacementCatalog
{
    // The read's one result shape, so one statement can return every row it needs: Kind, a scalar (the counter or a chain
    // head's sequence), the input key's assignment k, an identity row i, i's own key's assignment ia, and i's create pair p.
    private const int Scalar = 1;
    private const int KCol = 2;
    private const int ICol = 7;
    private const int IaCol = 15;
    private const int PCol = 20;

    private const string NoAssignment =
        "CAST(NULL AS binary(32)), CAST(NULL AS varbinary(256)), CAST(NULL AS varchar(32)), CAST(NULL AS bigint), CAST(NULL AS bigint)";

    private const string NoIdentity =
        "CAST(NULL AS binary(32)), CAST(NULL AS varchar(32)), CAST(NULL AS varchar(64)), CAST(NULL AS varchar(64)), "
        + "CAST(NULL AS binary(32)), CAST(NULL AS bigint), CAST(NULL AS tinyint), CAST(NULL AS binary(32))";

    private const string NoPair = "CAST(NULL AS binary(32)), CAST(NULL AS binary(32))";

    private const string IdentityColumns =
        "i.[IdentityKeyId], i.[ShardAlias], i.[ResourceType], i.[ResourceId], i.[PlacementKeyId], i.[PlacementEpoch], i.[State], i.[ReservationOwner], "
        + "ia.[PlacementKeyId], ia.[PlacementKey], ia.[ShardAlias], ia.[PlacementEpoch], ia.[Version], p.[SentinelKeyId], p.[ExpectedOwner]";

    // i's own key's assignment and the pair i is the target of. {hint} is the read's table hint.
    private const string IdentityJoins =
        "LEFT JOIN [placement].[Assignment] ia{hint} ON ia.[PlacementKeyId] = i.[PlacementKeyId] "
        + "LEFT JOIN [placement].[CreatePair] p{hint} ON p.[TargetKeyId] = i.[IdentityKeyId]";

    // The committed catalog version base. Never hinted: A3.3c's committer holds it, and a read needs only its committed value.
    private const string CounterBranch =
        "SELECT CAST(0 AS tinyint), c.[Value], " + NoAssignment + ", " + NoIdentity + ", " + NoAssignment + ", " + NoPair
        + " FROM [placement].[CatalogCounter] c WHERE c.[Singleton] = 1";

    private const string AssignmentBranch =
        "SELECT CAST(1 AS tinyint), CAST(NULL AS bigint), k.[PlacementKeyId], k.[PlacementKey], k.[ShardAlias], k.[PlacementEpoch], k.[Version], "
        + NoIdentity + ", " + NoAssignment + ", " + NoPair
        + " FROM [placement].[Assignment] k{hint} WHERE k.[PlacementKeyId] = @key";

    // A create's owner-resolved destination, joined to the key's assignment in the same access, so the owner and the row
    // at (owner, type, id) come from one read of k. The owner is not known before the read, so {owners} is a VALUES list
    // of (alias, keyed id) parameters, one per registered shard: k's alias picks its entry, and the destination is a
    // PK_Identity seek on that keyed id. An alias the registry does not hold picks none; the caller refuses it.
    private const string OwnerProbeBranch =
        "SELECT CAST(1 AS tinyint), CAST(NULL AS bigint), k.[PlacementKeyId], k.[PlacementKey], k.[ShardAlias], k.[PlacementEpoch], k.[Version], "
        + IdentityColumns
        + " FROM [placement].[Assignment] k{hint}"
        + " LEFT JOIN (VALUES {owners}) o([a], [k]) ON o.[a] = k.[ShardAlias]"
        + " LEFT JOIN [placement].[Identity] i{hint} ON i.[IdentityKeyId] = o.[k] "
        + IdentityJoins
        + " WHERE k.[PlacementKeyId] = @key";

    // {names} is a VALUES list of keyed-id parameters: each name is a PK_Identity seek on the keyed id derived from it.
    // A row is trusted only if its stored name re-derives that id, so the row found is the exact name asked for.
    private const string IdentityBranch =
        "SELECT CAST(2 AS tinyint), CAST(NULL AS bigint), " + NoAssignment + ", " + IdentityColumns
        + " FROM (VALUES {names}) n([k])"
        + " JOIN [placement].[Identity] i{hint} ON i.[IdentityKeyId] = n.[k] "
        + IdentityJoins;

    private const string HeadBranch =
        "SELECT CAST(3 AS tinyint), h.[Sequence], " + NoAssignment + ", " + NoIdentity + ", " + NoAssignment + ", " + NoPair
        + " FROM [unit].[ChainHead] h{hint} WHERE h.[Stream] = 0 AND h.[RecordKey] = @head";

    // The latest attempt on any consumed key that has no seal. {keys} is a VALUES list of (class, keyed) parameters;
    // {hint} is the read's table hint, as for the data read.
    private const string Barrier =
        """
        SELECT TOP (1) p.[AttemptId]
        FROM (VALUES {keys}) d([KeyClass], [Keyed])
        CROSS APPLY (SELECT TOP (1) m.[AttemptId] FROM [unit].[PendingMembership] m{hint}
                     WHERE m.[KeyClass] = d.[KeyClass] AND m.[Keyed] = d.[Keyed] ORDER BY m.[AttemptSeq] DESC) p
        WHERE NOT EXISTS (SELECT 1 FROM [unit].[Seal] s{hint} WHERE s.[AttemptId] = p.[AttemptId]);
        """;

    // Each write is decided by the key of every row its OUTPUT returns, never by a row count (#107): the caller requires
    // exactly the keys it wrote. OUTPUT goes INTO a table variable, read back in the same batch, because OUTPUT without
    // INTO fails on a table with an enabled trigger. A session SET ROWCOUNT that truncates a write, or its read-back,
    // returns fewer keys than the write must produce, which dooms the unit.
    private const string InsertAssignment =
        """
        DECLARE @written TABLE ([Key] binary(32) NOT NULL);
        INSERT INTO [placement].[Assignment] ([PlacementKeyId], [PlacementKey], [ShardAlias], [PlacementEpoch], [Version])
        OUTPUT inserted.[PlacementKeyId] INTO @written ([Key])
        VALUES (@key, @bytes, @alias, 1, 1);
        SELECT [Key] FROM @written;
        """;

    // Two statements in one batch: both identity rows, then the pair row that references them.
    private const string InsertPair =
        """
        DECLARE @written TABLE ([Key] binary(32) NOT NULL);
        INSERT INTO [placement].[Identity] ([IdentityKeyId], [ShardAlias], [ResourceType], [ResourceId], [PlacementKeyId], [PlacementEpoch], [State], [ReservationOwner])
        OUTPUT inserted.[IdentityKeyId] INTO @written ([Key])
        VALUES (@target, @alias, @type, @targetId, @key, @epoch, 0, @owner),
               (@sentinel, @alias, @type, @sentinelId, @key, @epoch, 0, @owner);
        INSERT INTO [placement].[CreatePair] ([TargetKeyId], [SentinelKeyId], [ExpectedOwner])
        OUTPUT inserted.[TargetKeyId] INTO @written ([Key])
        VALUES (@target, @sentinel, @owner);
        SELECT [Key] FROM @written;
        """;

    // The whole expected row, so the update can only change the row the decision was made from.
    private const string UpdateState =
        """
        DECLARE @written TABLE ([Key] binary(32) NOT NULL);
        UPDATE [placement].[Identity] SET [State] = @next
        OUTPUT inserted.[IdentityKeyId] INTO @written ([Key])
        WHERE [IdentityKeyId] = @id AND [State] = @from AND [ReservationOwner] = @owner AND [PlacementEpoch] = @epoch AND [PlacementKeyId] = @key;
        SELECT [Key] FROM @written;
        """;

    private static readonly IReadOnlyDictionary<string, string> NoFacts = new Dictionary<string, string>(StringComparer.Ordinal);

    private readonly SqlPlacementUnits _units;
    private readonly IPlacementKeyProtector _keys;
    private readonly ShardRegistry _registry;
    private readonly int _policyVersion;

    /// <param name="units">The units every mutation is enlisted in, and the fence a standalone read takes.</param>
    /// <param name="keys">The identity key protector; it must be the key lineage <paramref name="units"/> is configured for.</param>
    /// <param name="registry">The pinned registry; its version is reported unverified (R4).</param>
    /// <param name="policyVersion">The pinned policy version, at least 1; reported unverified (R4).</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="policyVersion"/> is less than 1.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="keys"/> is another key lineage than <paramref name="units"/>': a standalone read would derive keyed
    /// ids no row carries and report a proven miss.
    /// </exception>
    public SqlPlacementCatalog(SqlPlacementUnits units, IPlacementKeyProtector keys, ShardRegistry registry, int policyVersion)
    {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentOutOfRangeException.ThrowIfLessThan(policyVersion, 1);
        if (!string.Equals(keys.KeyId, units.KeyId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The key protector must be the units' key lineage.", nameof(keys));
        }

        _units = units;
        _keys = keys;
        _registry = registry;
        _policyVersion = policyVersion;
    }

    /// <inheritdoc/>
    public async Task<IPlacementUnitOfWork> BeginAsync(PlacementLockSet locks, CancellationToken cancellationToken = default) =>
        await _units.BeginAsync(locks, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    /// <remarks>
    /// M and E take nothing yet, so a staged unit is refused rather than opened without the stages it declares.
    /// Control-bearing units are excluded from the Part 1 candidate; control evidence is a prerequisite of the final v1
    /// freeze (#180, #187).
    /// </remarks>
    public Task<IPlacementUnitOfWork> BeginAsync(PlacementControlStages stages, PlacementLockSet locks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stages);
        ArgumentNullException.ThrowIfNull(locks);
        throw new NotSupportedException(
            "Control stages M and E are not implemented; control evidence is excluded from the Part 1 candidate (#180, #187).");
    }

    /// <inheritdoc/>
    /// <exception cref="PlacementUnavailableException">
    /// Also when the row found disagrees with its own key's assignment: another shard or epoch, or an unregistered shard.
    /// </exception>
    public async Task<IdentityRecord?> FindIdentityAsync(QualifiedIdentity identity, IPlacementUnitOfWork? unit = null, CancellationToken cancellationToken = default)
    {
        SqlPlacementUnitOfWork? owned = unit is null ? null : Own(unit);
        if (identity is null)
        {
            throw Refuse(owned, new ArgumentNullException(nameof(identity)));
        }

        return await InSessionAsync(owned, session => FindAsync(session, identity, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="PlacementUnavailableException">
    /// Also when a create's key is assigned to a shard the registry does not hold: the read probes the destination only
    /// under a registered owner, so it cannot answer for that one. Also when a returned identity row disagrees with its
    /// own key's assignment (another shard, another epoch, or an unregistered shard), or its key has no assignment. A row
    /// naming an unregistered shard (after a deregistration, say) is persisted-data inconsistency, never the router's
    /// <c>404</c> (<see cref="PlacementRejectReason.UnknownRequestedShard"/>): this relies on the host rejecting an unknown
    /// route alias before any catalog access (write placement), so the only unregistered alias a read can meet is a
    /// stored one.
    /// </exception>
    public async Task<RoutingSnapshot> ReadAsync(PlacementInput input, IPlacementUnitOfWork? unit = null, CancellationToken cancellationToken = default)
    {
        SqlPlacementUnitOfWork? owned = unit is null ? null : Own(unit);
        if (input is null)
        {
            throw Refuse(owned, new ArgumentNullException(nameof(input)));
        }

        if (input is not (CreatePlacement or ReplacePlacement or DeletePlacement))
        {
            throw Refuse(owned, new ArgumentException("Unknown placement input.", nameof(input)));
        }

        Guid activation = owned?.ActivationId ?? _units.ExpectedActivation;
        return await InSessionAsync(owned, session => SnapshotAsync(session, input, activation, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A present row is a decided loss: it is returned with nothing written or recorded, and the unit stays usable.
    /// Otherwise the claim records the effective change and its <see cref="EvidenceTransitions.Assigned"/> record at
    /// sequence 1 of the key's assignment chain, then inserts the assignment at epoch 1, version 1.
    /// </remarks>
    /// <exception cref="PlacementUnavailableException">
    /// Also when <paramref name="proposedShard"/> is not registered, or the insert's OUTPUT did not return exactly its one
    /// row; the unit is doomed.
    /// </exception>
    public async Task<Assignment> ClaimAsync(
        PlacementKey placementKey, ShardAlias proposedShard, long expectedVersion, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default)
    {
        SqlPlacementUnitOfWork owned = Own(unit);
        if (placementKey is null || proposedShard is null)
        {
            throw Refuse(owned, new ArgumentNullException(placementKey is null ? nameof(placementKey) : nameof(proposedShard)));
        }

        if (expectedVersion < 0)
        {
            throw Refuse(owned, new ArgumentOutOfRangeException(nameof(expectedVersion)));
        }

        return await EnlistedAsync(owned, session => ClaimInAsync(session, owned, placementKey, proposedShard, expectedVersion, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Both rows and the pair row are inserted in one batch, after every check and after both records are built, so a
    /// refusal writes nothing; anything after <see cref="SqlPlacementUnitOfWork.RecordEffectiveChange"/> dooms the unit.
    /// </para>
    /// <para>
    /// <b>The pair row's owner is provisional (R3).</b> <c>[CreatePair].[ExpectedOwner]</c> is
    /// <paramref name="reservationOwner"/> as supplied. The owner a pair expects is derived from the winning
    /// <c>Claimed</c> binding and checked bijectively at freeze (<c>CreatePairs.MatchAtFreeze</c>, A3.3c-1), before any
    /// append; a create commits only past that check and the per-kind rule (A3.3c-2c-2), which requires each of the two
    /// <c>Reserved</c> records to match the effective change this reservation records, by record key. Restore and
    /// reconciliation rebuild pairs from the frozen sentinel map,
    /// never by grouping identity rows with equal owners.
    /// </para>
    /// </remarks>
    public async Task<ReservedCreate> ReserveCreateAsync(
        QualifiedIdentity target,
        SentinelId sentinel,
        PlacementKey placementKey,
        long placementEpoch,
        ReservationOwner reservationOwner,
        IPlacementUnitOfWork unit,
        CancellationToken cancellationToken = default)
    {
        SqlPlacementUnitOfWork owned = Own(unit);
        if (target is null || sentinel is null || placementKey is null || reservationOwner is null)
        {
            string name = target is null ? nameof(target) : sentinel is null ? nameof(sentinel) : placementKey is null ? nameof(placementKey) : nameof(reservationOwner);
            throw Refuse(owned, new ArgumentNullException(name));
        }

        if (ReservedIdNamespace.IsReserved(target.Id))
        {
            throw Refuse(owned, new ArgumentException("A create target is never in the reserved root.", nameof(target)));
        }

        if (placementEpoch < 1)
        {
            throw Refuse(owned, new ArgumentOutOfRangeException(nameof(placementEpoch)));
        }

        return await EnlistedAsync(
                owned, session => ReserveInAsync(session, owned, target, sentinel, placementKey, placementEpoch, reservationOwner, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="PlacementUnavailableException">
    /// Also when the identity's chain has no head, or the update's OUTPUT did not return exactly its one row; the unit is
    /// doomed.
    /// </exception>
    public async Task<IdentityRecord> TransitionAsync(IdentityRecord expected, IdentityState nextState, IPlacementUnitOfWork unit, CancellationToken cancellationToken = default)
    {
        SqlPlacementUnitOfWork owned = Own(unit);
        if (expected is null)
        {
            throw Refuse(owned, new ArgumentNullException(nameof(expected)));
        }

        if (ReservedIdNamespace.IsReserved(expected.Identity.Id))
        {
            throw Refuse(owned, new ArgumentException("A sentinel is never transitioned.", nameof(expected)));
        }

        if (!CatalogRules.IsLegalSuccessor(expected.State, nextState))
        {
            throw Refuse(owned, new ArgumentException("The state does not follow the expected state.", nameof(nextState)));
        }

        return await EnlistedAsync(owned, session => TransitionInAsync(session, owned, expected, nextState, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IdentityRecord?> FindAsync(Session session, QualifiedIdentity identity, CancellationToken cancellationToken)
    {
        string keyed = IdentityKeyed(identity);
        CatalogRead read = await ReadRowsAsync(session, counter: false, key: null, ownerProbe: null, [keyed], head: null, cancellationToken).ConfigureAwait(false);
        await RequireSettledAsync(session, read, [new BarrierKey(PlacementLockClass.Identity, keyed)], cancellationToken).ConfigureAwait(false);

        // A found row must agree with its own key's assignment (shard, epoch, registered shard), as every locked read
        // requires; a create pair is no lookup's concern.
        CatalogIdentity? row = Trust(read).SingleOrDefault(candidate => candidate.Record.Identity == identity);
        if (row is not null)
        {
            CatalogRules.RequireConsistent(row, _registry);
        }

        return row?.Record;
    }

    private async Task<RoutingSnapshot> SnapshotAsync(Session session, PlacementInput input, Guid activation, CancellationToken cancellationToken)
    {
        PlacementKey? key = null;
        (ResourceType Type, ResourceId Id)? probe = null;
        QualifiedIdentity[] names;
        switch (input)
        {
            case CreatePlacement create:
                key = create.Key;
                probe = (create.Type, create.Id);
                names = create.RequestedShard is { } requested ? [new QualifiedIdentity(requested, create.Type, create.Id)] : [];
                break;
            case ReplacePlacement replace:
                key = replace.Key;
                names = [replace.Identity];
                break;
            default:
                names = [((DeletePlacement)input).Identity];
                break;
        }

        string? keyed = key is null ? null : PlacementKeyed(key);
        string[] nameKeys = [.. names.Select(IdentityKeyed)];
        CatalogRead read = await ReadRowsAsync(session, counter: true, keyed, probe, nameKeys, head: null, cancellationToken).ConfigureAwait(false);
        // A counter is never negative (CK_CatalogCounter_Value); one that is, with its check disabled, is untrusted data.
        if (read.Counter is not long counter || counter < 0)
        {
            throw new PlacementUnavailableException();
        }

        List<BarrierKey> inputs = [.. nameKeys.Select(name => new BarrierKey(PlacementLockClass.Identity, name))];
        if (keyed is not null)
        {
            inputs.Add(new BarrierKey(PlacementLockClass.Placement, keyed));
        }

        Assignment? assignment = read.KeyAssignment is null ? null : CatalogRules.TrustAssignment(_keys, read.KeyAssignment);
        if (probe is { } destination && assignment is not null)
        {
            // The owner decides the destination, so the destination is an input even when no row is there. The probe
            // read it only if the owner is registered; any other owner leaves it unread, so the read cannot answer.
            if (!_registry.TryGetByAlias(assignment.ShardAlias, out _))
            {
                throw new PlacementUnavailableException();
            }

            inputs.Add(new BarrierKey(PlacementLockClass.Identity, IdentityKeyed(new QualifiedIdentity(assignment.ShardAlias, destination.Type, destination.Id))));
        }

        await RequireSettledAsync(session, read, inputs, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<CatalogIdentity> identities = Trust(read);

        // As a lookup does: every row returned must agree with its own key's assignment, which the snapshot also holds
        // (Trust has already refused a row whose key has none). A consumer need not re-derive it to stay safe.
        foreach (CatalogIdentity row in identities)
        {
            CatalogRules.RequireConsistent(row, _registry);
        }

        Assignment[] assignments = [.. new[] { assignment }.OfType<Assignment>().Concat(identities.Select(row => row.KeyAssignment)).Distinct()];
        return new RoutingSnapshot(
            _registry.Version, 1, _policyVersion, new ActivationVersion(activation, counter), input, assignments, [.. identities.Select(row => row.Record)]);
    }

    private async Task<Assignment> ClaimInAsync(
        Session session, SqlPlacementUnitOfWork unit, PlacementKey key, ShardAlias proposedShard, long expectedVersion, CancellationToken cancellationToken)
    {
        (PlacementLockKey placementLock, PlacementLockKey headLock) = CreateEvidence.AssignmentLocks(_keys, key);
        unit.RequireLocks([placementLock, headLock]);

        CatalogRead read = await ReadRowsAsync(session, counter: false, placementLock.Keyed, ownerProbe: null, [], head: null, cancellationToken).ConfigureAwait(false);
        await RequireSettledAsync(session, read, [new BarrierKey(PlacementLockClass.Placement, placementLock.Keyed)], cancellationToken).ConfigureAwait(false);
        if (read.KeyAssignment is not null)
        {
            // A decided loss: a present row always wins. Nothing is written or recorded, and the unit stays usable.
            return CatalogRules.TrustAssignment(_keys, read.KeyAssignment);
        }

        if (expectedVersion > 0 || !_registry.TryGetByAlias(proposedShard, out _))
        {
            throw new PlacementUnavailableException();
        }

        // Decided to write: record first, so no row this claim writes can reach a commit unrecorded.
        var assignment = new Assignment(key, proposedShard, 1, 1);
        GenesisChange assigned = CreateEvidence.Assigned(_keys, key, proposedShard);
        unit.RecordEffectiveChange(assigned.RecordKey);
        unit.RecordClaimedAssignment(assignment, placementLock.Keyed);
        unit.RecordChange(Genesis(assigned, headLock));
        await WriteAsync(
                session,
                InsertAssignment,
                [Hash("@key", placementLock.Keyed), new SqlParameter("@bytes", SqlDbType.VarBinary, 256) { Value = Convert.FromHexString(key.Value) }, Text("@alias", proposedShard.Value, 32)],
                [placementLock.Keyed],
                cancellationToken)
            .ConfigureAwait(false);
        return assignment;
    }

    private async Task<ReservedCreate> ReserveInAsync(
        Session session,
        SqlPlacementUnitOfWork unit,
        QualifiedIdentity target,
        SentinelId sentinelId,
        PlacementKey key,
        long pinnedEpoch,
        ReservationOwner owner,
        CancellationToken cancellationToken)
    {
        QualifiedIdentity sentinel = sentinelId.For(target);
        ReserveLocks locks = CreateEvidence.ReserveLocks(_keys, target, sentinel);
        PlacementLockKey targetLock = locks.Target;
        PlacementLockKey sentinelLock = locks.Sentinel;
        unit.RequireLocks([targetLock, sentinelLock, locks.TargetHead, locks.SentinelHead]);

        string keyed = PlacementKeyed(key);
        CatalogRead read = await ReadRowsAsync(session, counter: false, keyed, ownerProbe: null, [targetLock.Keyed, sentinelLock.Keyed], head: null, cancellationToken)
            .ConfigureAwait(false);
        await RequireSettledAsync(
                session,
                read,
                [
                    new BarrierKey(PlacementLockClass.Placement, keyed),
                    new BarrierKey(PlacementLockClass.Identity, targetLock.Keyed),
                    new BarrierKey(PlacementLockClass.Identity, sentinelLock.Keyed),
                ],
                cancellationToken)
            .ConfigureAwait(false);
        Assignment? assignment = read.KeyAssignment is null ? null : CatalogRules.TrustAssignment(_keys, read.KeyAssignment);
        IReadOnlyList<CatalogIdentity> rows = Trust(read);
        long epoch = CatalogRules.DecideReserve(
            target,
            assignment,
            rows.SingleOrDefault(row => row.Record.Identity == target),
            rows.SingleOrDefault(row => row.Record.Identity == sentinel),
            sentinelLock.Keyed,
            owner,
            pinnedEpoch,
            _registry);

        // Built before anything is written, so a key that does not fit the target refuses with nothing written.
        ReservedCreate reserved = CreateEvidence.Pair(target, sentinelId, key, epoch, owner);

        // Decided to write: record first, so no row this reservation writes can reach a commit unrecorded. The pair is
        // recorded with the change, so the unit's freeze-time match (Addendum 9 R3) sees every pair the unit reserved, and
        // its freeze-time read-back checks that pair's rows under the keyed ids this reservation already holds.
        (GenesisChange targetGenesis, GenesisChange sentinelGenesis) = CreateEvidence.Reserved(_keys, reserved);
        unit.RecordEffectiveChange(targetGenesis.RecordKey, sentinelGenesis.RecordKey);
        unit.RecordReservedCreate(reserved, new CreateKeyIds(keyed, targetLock.Keyed, sentinelLock.Keyed));
        unit.RecordChange(Genesis(targetGenesis, locks.TargetHead));
        unit.RecordChange(Genesis(sentinelGenesis, locks.SentinelHead));
        await WriteAsync(
                session,
                InsertPair,
                [
                    Hash("@target", targetLock.Keyed),
                    Hash("@sentinel", sentinelLock.Keyed),
                    Text("@alias", target.ShardAlias.Value, 32),
                    Text("@type", target.Type.Value, 64),
                    Text("@targetId", target.Id.Value, 64),
                    Text("@sentinelId", sentinel.Id.Value, 64),
                    Hash("@key", keyed),
                    new SqlParameter("@epoch", SqlDbType.BigInt) { Value = epoch },
                    Hash("@owner", owner.Value),
                ],
                [targetLock.Keyed, sentinelLock.Keyed, targetLock.Keyed],
                cancellationToken)
            .ConfigureAwait(false);
        return reserved;
    }

    private async Task<IdentityRecord> TransitionInAsync(
        Session session, SqlPlacementUnitOfWork unit, IdentityRecord expected, IdentityState next, CancellationToken cancellationToken)
    {
        QualifiedIdentity identity = expected.Identity;
        PlacementFrame chain = PlacementFrame.Chain(EvidenceChainKind.Identity, PlacementFrame.Exact(identity));
        PlacementLockKey identityLock = _keys.ProtectLock(PlacementLockClass.Identity, PlacementFrame.Exact(identity));
        PlacementLockKey headLock = _keys.ProtectLock(PlacementLockClass.EvidenceHead, chain);
        unit.RequireLocks([identityLock, headLock]);

        string recordKey = _keys.ProtectRecordKey(chain);
        CatalogRead read = await ReadRowsAsync(session, counter: false, key: null, ownerProbe: null, [identityLock.Keyed], recordKey, cancellationToken).ConfigureAwait(false);
        await RequireSettledAsync(session, read, [new BarrierKey(PlacementLockClass.Identity, identityLock.Keyed)], cancellationToken).ConfigureAwait(false);
        long head = CatalogRules.DecideTransition(expected, Trust(read).SingleOrDefault(row => row.Record.Identity == identity), read.HeadSequence, _registry);
        string transition = CatalogRules.TransitionName(expected.State, next);

        // Decided to write: record first. The update names the whole expected row, so an OUTPUT of anything but this
        // row means the row changed under K, which is inconsistent: a doom and a 503, never a quiet loss.
        string placementKeyed = PlacementKeyed(expected.PlacementKey);
        var written = new IdentityRecord(identity, expected.PlacementKey, expected.PlacementEpoch, next, expected.ReservationOwner);
        unit.RecordEffectiveChange(recordKey);
        unit.RecordIdentityTransition(written, identityLock.Keyed, placementKeyed);
        unit.RecordChange(new UnitChange(
            EvidenceStream.Placement, recordKey, head + 1, transition, new Target(identity.ShardAlias, 1, expected.PlacementEpoch), NoFacts, headLock));
        await WriteAsync(
                session,
                UpdateState,
                [
                    Hash("@id", identityLock.Keyed),
                    new SqlParameter("@next", SqlDbType.TinyInt) { Value = (byte)next },
                    new SqlParameter("@from", SqlDbType.TinyInt) { Value = (byte)expected.State },
                    Hash("@owner", expected.ReservationOwner.Value),
                    new SqlParameter("@epoch", SqlDbType.BigInt) { Value = expected.PlacementEpoch },
                    Hash("@key", placementKeyed),
                ],
                [identityLock.Keyed],
                cancellationToken)
            .ConfigureAwait(false);
        return written;
    }

    // One statement for every row the operation consumes: enlisted, each row latest-committed; standalone, one snapshot.
    private async Task<CatalogRead> ReadRowsAsync(
        Session session,
        bool counter,
        string? key,
        (ResourceType Type, ResourceId Id)? ownerProbe,
        string[] names,
        string? head,
        CancellationToken cancellationToken)
    {
        List<string> branches = [];
        List<SqlParameter> parameters = [];
        if (counter)
        {
            branches.Add(CounterBranch);
        }

        if (key is not null)
        {
            parameters.Add(Hash("@key", key));
            IReadOnlyList<ShardDescriptor> owners = _registry.Shards;
            if (ownerProbe is { } probe && owners.Count > 0)
            {
                branches.Add(OwnerProbeBranch.Replace(
                    "{owners}", string.Join(", ", owners.Select((_, n) => string.Create(CultureInfo.InvariantCulture, $"(@o{n}a, @o{n}k)"))), StringComparison.Ordinal));
                for (int n = 0; n < owners.Count; n++)
                {
                    ShardAlias owner = owners[n].Alias;
                    parameters.Add(Text(string.Create(CultureInfo.InvariantCulture, $"@o{n}a"), owner.Value, 32));
                    parameters.Add(Hash(string.Create(CultureInfo.InvariantCulture, $"@o{n}k"), IdentityKeyed(new QualifiedIdentity(owner, probe.Type, probe.Id))));
                }
            }
            else
            {
                branches.Add(AssignmentBranch);
            }
        }

        if (names.Length > 0)
        {
            branches.Add(IdentityBranch.Replace(
                "{names}", string.Join(", ", names.Select((_, n) => string.Create(CultureInfo.InvariantCulture, $"(@n{n})"))), StringComparison.Ordinal));
            for (int n = 0; n < names.Length; n++)
            {
                parameters.Add(Hash(string.Create(CultureInfo.InvariantCulture, $"@n{n}"), names[n]));
            }
        }

        if (head is not null)
        {
            branches.Add(HeadBranch);
            parameters.Add(Hash("@head", head));
        }

        // A missing row is a valid answer here, so the read cannot detect truncation the way a write does by its OUTPUT:
        // pin ROWCOUNT inside the batch, so a nonzero session SET ROWCOUNT cannot silently drop a row it decides from.
        // Every read binds a parameter, so SqlClient runs it through sp_executesql, and a SET there reverts when the batch
        // returns: the session's own setting is left as it was.
        string text = "SET ROWCOUNT 0; " + string.Join(" UNION ALL ", branches).Replace("{hint}", session.TableHint, StringComparison.Ordinal) + ";";

        return await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    long? counterValue = null;
                    long? headSequence = null;
                    StoredAssignment? keyAssignment = null;
                    List<StoredIdentity> identities = [];
                    await using SqlCommand command = Command(session, text, parameters);
                    await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        switch (reader.GetByte(0))
                        {
                            case 0:
                                counterValue = reader.GetInt64(Scalar);
                                break;
                            case 1:
                                keyAssignment = AssignmentAt(reader, KCol);
                                if (!await reader.IsDBNullAsync(ICol, cancellationToken).ConfigureAwait(false))
                                {
                                    identities.Add(IdentityAt(reader));
                                }

                                break;
                            case 2:
                                identities.Add(IdentityAt(reader));
                                break;
                            default:
                                headSequence = reader.GetInt64(Scalar);
                                break;
                        }
                    }

                    return new CatalogRead(counterValue, keyAssignment, identities, headSequence);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The pending-membership barrier (R6.1): every key the read decided on must have a settled latest attempt. That is
    /// each input key, whether or not the read found a row for it, and every row the read consumed, whether or not the
    /// unit's locks cover it.
    /// </summary>
    /// <remarks>
    /// Sound as a second statement after the read: an attempt's membership rows commit atomically with its catalog rows,
    /// on every key it locked (the unit stages them in its own transaction before it commits; the seal follows in another),
    /// so a key the read decided on, whether it found a row there or not, has the membership of every attempt committed
    /// before the read; this statement starts later and reads membership and seals committed by then; membership is never
    /// deleted; a newer attempt on a key cannot write before the older one is settled; and the unit's own membership is
    /// written only at its commit. An attempt committed between the two statements can only make the barrier ask for a
    /// settlement the read did not need. Enlisted, both statements read latest-committed (<c>READCOMMITTEDLOCK</c>).
    /// Standalone, each reads its own statement snapshot and takes no hint, so it never waits on another unit's
    /// uncommitted membership: a unit whose catalog rows the read saw had committed, and its membership with them.
    /// </remarks>
    private async Task RequireSettledAsync(Session session, CatalogRead read, IReadOnlyList<BarrierKey> inputs, CancellationToken cancellationToken)
    {
        IReadOnlyList<BarrierKey> keys = CatalogRules.BarrierKeys(inputs, read.KeyAssignment is null ? [] : [read.KeyAssignment], read.Identities);
        List<SqlParameter> parameters = [];
        for (int n = 0; n < keys.Count; n++)
        {
            parameters.Add(new SqlParameter(string.Create(CultureInfo.InvariantCulture, $"@c{n}"), SqlDbType.TinyInt) { Value = (byte)keys[n].Class });
            parameters.Add(Hash(string.Create(CultureInfo.InvariantCulture, $"@k{n}"), keys[n].Keyed));
        }

        string values = string.Join(", ", keys.Select((_, n) => string.Create(CultureInfo.InvariantCulture, $"(@c{n}, @k{n})")));
        string text = Barrier.Replace("{keys}", values, StringComparison.Ordinal).Replace("{hint}", session.TableHint, StringComparison.Ordinal);
        object? latest = await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    await using SqlCommand command = Command(session, text, parameters);
                    return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (latest is Guid attempt)
        {
            throw new PlacementSettlementRequiredException(attempt);
        }
    }

    // Trusts every identity row read, once per keyed id; the same row read twice with different content is inconsistent.
    private List<CatalogIdentity> Trust(CatalogRead read)
    {
        List<CatalogIdentity> trusted = [];
        foreach (StoredIdentity stored in read.Identities)
        {
            CatalogIdentity row = CatalogRules.TrustIdentity(_keys, stored);
            CatalogIdentity? seen = trusted.Find(t => string.Equals(t.KeyId, row.KeyId, StringComparison.Ordinal));
            if (seen is null)
            {
                trusted.Add(row);
            }
            else if (seen != row)
            {
                throw new PlacementUnavailableException();
            }
        }

        return trusted;
    }

    // A unit is this catalog's only if this catalog's SqlPlacementUnits opened it: another instance's unit (another
    // database, perhaps, under the same activation and key) is refused before any SQL. Not doomed: it is not this
    // catalog's to doom.
    private SqlPlacementUnitOfWork Own(IPlacementUnitOfWork unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return unit is SqlPlacementUnitOfWork sql && sql.OpenedBy(_units)
            ? sql
            : throw new ArgumentException("The unit is not from this catalog.", nameof(unit));
    }

    // Any failed operation dooms its unit, a refused argument included.
    private static Exception Refuse(SqlPlacementUnitOfWork? unit, Exception refusal)
    {
        unit?.Doom();
        return refusal;
    }

    private Task<T> InSessionAsync<T>(SqlPlacementUnitOfWork? unit, Func<Session, Task<T>> body, CancellationToken cancellationToken) =>
        unit is null ? StandaloneAsync(body, cancellationToken) : EnlistedAsync(unit, body, cancellationToken);

    // A short read transaction under shared F; disposing rolls it back and releases F. Not a unit, so never restarted: a
    // deadlock is a 503 like any other store failure. Only a SqlException is mapped here: SqlClient's other failures are
    // mapped where they arise (PlacementSqlBoundary), and nothing else in the body is a store failure.
    private async Task<T> StandaloneAsync<T>(Func<Session, Task<T>> body, CancellationToken cancellationToken)
    {
        (SqlConnection connection, SqlTransaction transaction) = await _units.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await body(new Session(connection, transaction, Enlisted: false)).ConfigureAwait(false);
        }
        catch (SqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlacementUnavailableException();
        }
        finally
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Borrows the unit's connection and transaction. A body that returns normally (a read, or a decided loss) leaves the
    // unit as it was; every failure dooms it, and a deadlock also marks it the victim so the runner restarts it. Every
    // store failure reaches the caller as a 503 (a SqlException here, any other SqlClient failure from
    // PlacementSqlBoundary), the caller's own cancellation as itself, and the unit's own refusals (its "no longer usable"
    // InvalidOperationException among them) and the catalog's decisions pass through unchanged.
    //
    // The unit's own refusals come first, outside that scope, with nothing read or written yet: "no longer usable", and for
    // a usable unit its settle-before-any-write signal, which is the runner's control signal, not a failure. Both leave the
    // unit as it is; the unit keeps repeating the signal, its commit included (#154). A settlement the barrier finds is
    // different: the unit does not know it, so that read dooms the unit, and a body that caught the signal cannot commit
    // past it.
    private async Task<T> EnlistedAsync<T>(SqlPlacementUnitOfWork unit, Func<Session, Task<T>> body, CancellationToken cancellationToken)
    {
        unit.RequireUsable();
        try
        {
            if (!string.Equals(unit.Locks.KeyId, _keys.KeyId, StringComparison.Ordinal))
            {
                throw new PlacementUnavailableException();
            }

            ISqlUnitContext context = unit;
            return await body(new Session(context.Connection, context.Transaction, Enlisted: true)).ConfigureAwait(false);
        }
        catch (SqlException sql)
        {
            if (sql.Errors.Cast<SqlError>().Any(error => error.Number == SqlPlacementUnits.DeadlockVictimError) && !cancellationToken.IsCancellationRequested)
            {
                unit.MarkDeadlockVictim();
                throw new PlacementDeadlockVictimException();
            }

            unit.Doom();
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlacementUnavailableException();
        }
        catch
        {
            unit.Doom();
            throw;
        }
    }

    // Runs a write and requires its OUTPUT to name exactly the expected keys, in any order. A write that did not produce
    // exactly its rows is inconsistent, never a loss: every loss was decided before it.
    private async Task WriteAsync(
        Session session, string text, IReadOnlyList<SqlParameter> parameters, IReadOnlyList<string> expected, CancellationToken cancellationToken)
    {
        List<string> written = await PlacementSqlBoundary.RunAsync(
                async () =>
                {
                    List<string> keys = [];
                    await using SqlCommand command = Command(session, text, parameters);
                    await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        keys.Add(Convert.ToHexStringLower(await reader.GetFieldValueAsync<byte[]>(0, cancellationToken).ConfigureAwait(false)));
                    }

                    return keys;
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (!written.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            throw new PlacementUnavailableException();
        }
    }

    // The text is composed only from this class's constants and parameter indices; every value is a parameter.
    private SqlCommand Command(Session session, string text, IReadOnlyList<SqlParameter> parameters)
    {
#pragma warning disable CA2100
        var command = new SqlCommand(text, session.Connection, session.Transaction) { CommandTimeout = _units.CommandTimeoutSeconds };
#pragma warning restore CA2100
        command.Parameters.AddRange([.. parameters]);
        return command;
    }

    // A placement chain's genesis change as the unit records it: sequence 1, no facts, under the chain's head lock.
    private static UnitChange Genesis(GenesisChange change, PlacementLockKey headLock) =>
        new(EvidenceStream.Placement, change.RecordKey, 1, change.Transition, change.Target, NoFacts, headLock);

    private string PlacementKeyed(PlacementKey key) => CreateEvidence.PlacementKeyId(_keys, key);

    // An identity row's [IdentityKeyId] is its exact identity's lock keyed id, so a name is a PK_Identity seek.
    private string IdentityKeyed(QualifiedIdentity identity) => CreateEvidence.IdentityKeyId(_keys, identity);

    private static StoredAssignment AssignmentAt(SqlDataReader reader, int at) => new(
        reader.GetFieldValue<byte[]>(at),
        reader.GetFieldValue<byte[]>(at + 1),
        reader.GetString(at + 2),
        reader.GetInt64(at + 3),
        reader.GetInt64(at + 4));

    private static StoredIdentity IdentityAt(SqlDataReader reader) => new(
        reader.GetFieldValue<byte[]>(ICol),
        reader.GetString(ICol + 1),
        reader.GetString(ICol + 2),
        reader.GetString(ICol + 3),
        reader.GetFieldValue<byte[]>(ICol + 4),
        reader.GetInt64(ICol + 5),
        reader.GetByte(ICol + 6),
        reader.GetFieldValue<byte[]>(ICol + 7),
        reader.IsDBNull(IaCol) ? null : AssignmentAt(reader, IaCol),
        reader.IsDBNull(PCol) ? null : new StoredPair(reader.GetFieldValue<byte[]>(PCol), reader.GetFieldValue<byte[]>(PCol + 1)));

    private static SqlParameter Hash(string name, string hex) => new(name, SqlDbType.Binary, 32) { Value = Convert.FromHexString(hex) };

    private static SqlParameter Text(string name, string value, int size) => new(name, SqlDbType.VarChar, size) { Value = value };

    /// <summary>The table hint every catalog statement's <c>{hint}</c> takes, enlisted or standalone.</summary>
    /// <remarks>
    /// Enlisted, every row is latest-committed, so the rows under the unit's K cannot change under it, and every table is
    /// sought by key (FORCESEEK, #178): a scan would ask for a shared lock on other units' uncommitted, unrelated rows and
    /// wait for them (the barrier did, unhinted, in CI run 52293629350). Each table here has a key or key prefix to seek
    /// on. Standalone, no hint: each statement reads one READ_COMMITTED_SNAPSHOT snapshot and waits on no other
    /// transaction's locks, whatever its access path.
    /// </remarks>
    internal static string TableHint(bool enlisted) => enlisted ? " WITH (READCOMMITTEDLOCK, FORCESEEK)" : string.Empty;

    private readonly record struct Session(SqlConnection Connection, SqlTransaction Transaction, bool Enlisted)
    {
        public string TableHint => SqlPlacementCatalog.TableHint(Enlisted);
    }

    private sealed record CatalogRead(long? Counter, StoredAssignment? KeyAssignment, IReadOnlyList<StoredIdentity> Identities, long? HeadSequence);
}
