using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using static Ignixa.Federation.Shards.Capabilities.Refresh.ReferencePathTerms;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// Finds the witnesses of a reference certification run in the owners' bounded inventories, or settles why there are none.
/// </summary>
/// <remarks>
/// <para>For each pair of owners it looks for a shared Patient id (ordinal) for which the inventory holds, on each owner, an
/// Observation per exact spelling (relative, its own absolute URL, the other owner's absolute URL), an unrelated control, a
/// further Patient the forward chain's name probe can leave out, and a named shared Patient; and on every owner, the id
/// stored under every registered base, since the pair's lookups are sent to every owner and each is held to the
/// excluded-control invariant (<see cref="ReferenceListPattern.ExcludedControls"/>). Every combination is searched. Every
/// source must also store references to Patients enough to draw a list of every shape it can be served
/// (<see cref="ReferenceListPattern.Servable"/>) under every assignment of other owners to it
/// (<see cref="ReferenceListPattern.Assignments"/>) in every wire arrangement the served builders can give it
/// (<see cref="ReferenceListPattern.Arrangements"/>), each list holding that same invariant
/// (<see cref="ReferenceListPattern.Draw(StoredSpellings, IReadOnlyList{ShardId}, IReadOnlyList{ShardId}, int[])"/>).</para>/// <para><b>Proven absence versus a bound.</b> Every owner's inventory is read up to
/// <see cref="ReferenceProbeBudget.MaxRowsPerSearch"/> rows and within the run's budget. Only an inventory read to its end
/// proves what it lacks absent (<see cref="ReferenceCertificationOutcome.NoWitnesses"/>); a row-capped or budget-cut prefix
/// never does. Without proven absence and without a complete witness set within the prefixes, the outcome is
/// <see cref="ReferenceCertificationOutcome.NotWithinBound"/>: the Patient view, reported as truncated. Proven absence for any
/// pair settles first, in any registry order. A malformed or undecodable inventory page, an oversized page, a repeated row
/// or cursor, or any other failure that is not the run running out propagates: it is a contract failure, never a bound.</para>
/// </remarks>
internal sealed class ReferenceWitnessDiscovery(
    ShardCapabilitySnapshot start,
    ReferenceProbeClient client,
    ReferenceInventory inventory,
    ReferenceStep step,
    CancellationToken caller,
    CancellationToken token)
{
    // Every witness set needs the shared Patient and a further Patient on each owner, which the forward chain's name probe
    // must leave out.
    private const int MinimumPatients = 2;

    private bool _ranOut;

    // Every owner, in the run's one canonical order.
    private IReadOnlyList<ShardDescriptor> Shards { get; } = InShardIdOrder(start.Descriptors);

    // Every owner's id, in the same order.
    private IReadOnlyList<ShardId> Registered => [.. Shards.Select(shard => shard.Id)];

    // Every owner's id in registry order: the order the served builders put a list's owners in, so its wire arrangement.
    private IReadOnlyList<ShardId> WireOrder => [.. start.Descriptors.OrderBy(shard => shard.Ordinal).Select(shard => shard.Id)];

    private ShardRegistry Registry => start.Registry;

    /// <summary>Reads the inventories and finds a complete witness set for every pair of owners, or settles the outcome.</summary>
    /// <returns><see cref="Found"/> with the witnesses, or <see cref="Settled"/> with absence or a bound.</returns>
    public async Task<Result> DiscoverAsync()
    {
        await ReadInventoriesAsync(PatientType, inventory.Patients).ConfigureAwait(false);
        if (!TryCollisions(out List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions, out (ShardDescriptor A, ShardDescriptor B) stopped))
        {
            return new Settled(NotWithinBound(stopped.A, stopped.B, partial: false, listsRanOut: true));
        }

        if (SettleFromPatients(collisions) is { } settled)
        {
            return settled;
        }

        await ReadInventoriesAsync(ObservationType, inventory.Observations).ConfigureAwait(false);
        return Decide(collisions);
    }

    /// <summary>Gets or sets a test seam called at fixed points of the work ("pair", "candidate", "draw"); never set in production.</summary>
    internal Action<string>? Checkpoint { get; set; }

    /// <summary>
    /// What the Patient inventories alone settle, before any Observation is read: a pair proven to share no Patient, an owner
    /// with too few Patients, or a pair whose prefixes share none.
    /// </summary>
    /// <param name="collisions">Every owner pair with the Patient ids both inventories hold.</param>
    /// <returns>The settlement, or <see langword="null"/> when the Observation inventories must be read.</returns>
    internal Settled? SettleFromPatients(IReadOnlyList<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions)
    {
        // Every pair of owners must be witnessed, so one pair whose completed Patient inventories share no id proves the set
        // absent, whichever pair the registry lists first.
        if (collisions.FirstOrDefault(pair => pair.Ids.Length == 0 && PatientsComplete(pair.A) && PatientsComplete(pair.B)) is { A: { } lonelyA, B: { } lonelyB })
        {
            return Settle(new ReferenceCertificationOutcome.NoWitnesses(lonelyA, lonelyB, "shared-patient"), lonelyA, lonelyB, partial: false);
        }

        // An owner whose completed Patient inventory holds no Patient beside the shared one proves absence from the Patient
        // inventories alone: settled before any Observation is read, so no Observation failure can turn it cold. The
        // catalog's replay probe needs two Patients too, but it is a separate, earlier read.
        if (Shards.FirstOrDefault(shard => PatientsComplete(shard) && inventory.Patients[shard.Id].Rows.Count < MinimumPatients) is { } small)
        {
            return Settle(new ReferenceCertificationOutcome.NoWitnesses(small, PeerOf(small, collisions), "other-patient"), small, PeerOf(small, collisions), partial: false);
        }

        // A pair whose Patient prefixes share no id cannot be witnessed within the bound; no Observation is read for it.
        if (collisions.FirstOrDefault(pair => pair.Ids.Length == 0) is { A: { } boundA, B: { } boundB })
        {
            return Settle(NotWithinBound(boundA, boundB, partial: false, listsRanOut: false), boundA, boundB, partial: false);
        }

        return null;
    }

    /// <summary>
    /// Decides from the inventories already read, with no further I/O: a complete witness set for every pair, proven absence,
    /// or a bound, over <paramref name="collisions"/> as <see cref="TryCollisions"/> enumerated them, never intersected again.
    /// Every pair's Patient inventories share an id, as <see cref="DiscoverAsync"/> has checked by then. The run's
    /// deadline is observed at every pair and every candidate id, whether or not it reaches name classification, and before
    /// witnesses are returned, and again at every settlement: once it has passed, the run settles on the budget bound, never on
    /// absence or witnesses.
    /// </summary>
    /// <param name="collisions">Every owner pair with the Patient ids both inventories hold.</param>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    /// <returns><see cref="Found"/> with the witnesses, or <see cref="Settled"/> with absence or a bound.</returns>
    internal Result Decide(IReadOnlyList<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions)
    {

        // Absence first, for every pair, from the inexpensive prerequisites in both directions: one owner ruling an id out
        // settles it. Only an owner whose inventories were read
        // to their end rules anything out, and a pair's enumerated ids are all of them only when both Patient inventories
        // were: a prefix's unread tail could hold what is missing.
        var candidates = new List<(ReferenceWitness A, ReferenceWitness B)>();
        var unresolved = new List<(ShardDescriptor A, ShardDescriptor B)>();
        foreach ((ShardDescriptor a, ShardDescriptor b, string[] ids) in collisions)
        {
            if (DeadlinePassed())
            {
                return new Settled(NotWithinBound(a, b, partial: ids.Length > 0, listsRanOut: true));
            }

            (ShardDescriptor Owner, ShardDescriptor Other, string Missing)? incomplete = null;
            (ReferenceWitness A, ReferenceWitness B)? found = null;
            (ReferenceWitness A, ReferenceWitness B)? fallback = null;
            bool undecided = false;
            foreach (string id in ids)
            {
                if (DeadlinePassed())
                {
                    return new Settled(NotWithinBound(a, b, partial: true, listsRanOut: true));
                }

                (ReferenceWitness? ca, string? missingA) = FindCandidate(a, b, id);
                (ReferenceWitness? cb, string? missingB) = FindCandidate(b, a, id);
                Checkpoint?.Invoke("candidate");
                if (ca is not null && cb is not null)
                {
                    // The pair's lookups (one key, the other, both) are sent to every owner, and each is held to the same
                    // invariant as every list: every owner must store the id under every base a lookup leaves out, so in
                    // practice under every registered base, and on every owner each key is an arm whose positive must be stored
                    // in an exact spelling (on an owner outside the pair, the exact unversioned absolute URL the lookup sends).
                    // Every owner missing one is weighed: one read to its end proves the set absent whatever the registry
                    // lists before it.
                    ResourceId parsed = ResourceId.Parse(id);
                    ResourceKey[] pairKeys = [Key(a, PatientType, parsed), Key(b, PatientType, parsed)];
                    ShardDescriptor[] unwitnessed =
                    [
                        .. Shards.Where(source => !pairKeys.All(key => ReferenceListPattern.IsWitnessed([key], Registered, inventory.Spellings(source)))),
                    ];
                    if (unwitnessed.Length == 0)
                    {
                        // Prefer an id whose two names give each pair owner a Patient of its own that one of them must leave
                        // out, so the forward-chain probes discriminate on both; otherwise the first, which verification then
                        // finds incomplete unless another pair's names cover the owner.
                        fallback ??= (ca, cb);
                        // Classifying names is bounded per Patient but runs over every inventoried row: the run's deadline stops it
                        // as running out, like the list drawing, and the caller's cancellation propagates.
                        HashSet<ShardId> controlled;
                        try
                        {
                            controlled = [.. inventory.Unrelated(ca.Name, token).Concat(inventory.Unrelated(cb.Name, token)).Select(key => key.Shard)];
                        }
                        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
                        {
                            return new Settled(NotWithinBound(a, b, partial: true, listsRanOut: true));
                        }

                        if (controlled.Contains(a.Id) && controlled.Contains(b.Id))
                        {
                            found = (ca, cb);
                            break;
                        }

                        continue;
                    }

                    if (unwitnessed.FirstOrDefault(Conclusive) is { } proven)
                    {
                        // Named against the pair owner whose exact spelling is missing, or the first owner whose base the id is
                        // not stored under on it in every spelling class, or the pair's other owner when that is its own base.
                        StoredSpellings spellings = inventory.Spellings(proven);
                        if (proven != a && proven != b && pairKeys.FirstOrDefault(key => !spellings.IsPositive(key)) is { } inexact)
                        {
                            incomplete ??= (proven, inexact.Shard == a.Id ? a : b, "third-party-foreign-absolute");
                        }
                        else
                        {
                            ShardDescriptor unnamed = Shards.First(owner => !spellings.IsPositive(Key(owner, PatientType, parsed)));
                            incomplete ??= (proven, unnamed != proven ? unnamed : proven == a ? b : a, "same-id-control");
                        }
                    }                    else
                    {
                        undecided = true;
                    }

                    continue;
                }

                missingA = missingA is not null && Conclusive(a) ? missingA : null;
                missingB = missingB is not null && Conclusive(b) ? missingB : null;
                if (missingA is null && missingB is null)
                {
                    undecided = true;
                    continue;
                }

                incomplete ??= missingA is not null ? (a, b, missingA) : (b, a, missingB!);
            }

            if ((found ?? fallback) is { } pair)
            {
                candidates.Add(pair);
            }
            else if (!undecided && PatientsComplete(a) && PatientsComplete(b))
            {
                (ShardDescriptor owner, ShardDescriptor other, string missing) = incomplete ?? (a, b, "shared-patient");
                return Settle(new ReferenceCertificationOutcome.NoWitnesses(owner, other, missing), a, b, partial: true);
            }
            else
            {
                unresolved.Add((a, b));
            }
        }

        // Every source is sent lists of up to the certified bound in every shape the registry can serve it, so each
        // shape needs a list whose every arm is a Patient the source stores a reference to, each a distinguishable arm.
        // A shape whose search tried every candidate in an inventory read to its end and drew none proves the set absent; in
        // a prefix the rest might be unread, and a search that stopped at its choice budget proves nothing either way.
        IReadOnlyList<ReferenceListPattern> patterns = ReferenceListPattern.Servable(Shards.Count);
        var lists = new Dictionary<ShardId, IReadOnlyList<(ReferenceListPattern Pattern, ResourceKey[] Keys)>>();
        ShardDescriptor? unlisted = null;
        bool drawsRanOut = false;
        foreach (ShardDescriptor shard in Shards)
        {
            // Every concrete assignment of other owners, not one: a backend may treat a list under one owner's base
            // differently from the same shape under another's.
            ReferenceListPattern.Draws draws = ReferenceListPattern.DrawEvery(patterns, inventory.Spellings(shard), Registered, WireOrder, Conclusive(shard), caller, token);
            Checkpoint?.Invoke("draw");
            if (draws.Absent is { } absentShape)
            {
                return Settle(new ReferenceCertificationOutcome.NoWitnesses(shard, PeerOf(shard, collisions), $"reference-list {absentShape}"), shard, PeerOf(shard, collisions), partial: true);
            }

            if (draws.Lists is { } drawn)
            {
                lists[shard.Id] = drawn;
            }
            else
            {
                unlisted ??= shard;
                drawsRanOut |= draws.RanOut;
            }
        }
        // Nothing proven absent, but no complete witness set within the bound either: the Patient view, reported as truncated,
        // and as the budget running out when a list search stopped at its own.
        if (unresolved.FirstOrDefault() is { A: { } openA, B: { } openB })
        {
            return Settle(NotWithinBound(openA, openB, partial: true, drawsRanOut), openA, openB, partial: true);
        }

        if (unlisted is not null)
        {
            return Settle(NotWithinBound(unlisted, PeerOf(unlisted, collisions), partial: true, drawsRanOut), unlisted, PeerOf(unlisted, collisions), partial: true);
        }

        List<(ReferenceWitness A, ReferenceWitness B)> witnesses = candidates;
        Dictionary<ShardId, ShardDescriptor> partners = [];
        foreach ((ReferenceWitness a, ReferenceWitness b) in witnesses)
        {
            partners.TryAdd(a.Owner.Id, b.Owner);
            partners.TryAdd(b.Owner.Id, a.Owner);
        }

        // The final set is built: a cancellation that arrived while it was is observed before it is returned.
        var set = new ReferenceWitnessSet(witnesses, partners, lists);
        if (DeadlinePassed())
        {
            (ReferenceWitness first, ReferenceWitness second) = witnesses[0];
            return new Settled(NotWithinBound(first.Owner, second.Owner, partial: true, listsRanOut: true));
        }

        return new Found(set);
    }

    /// <summary>
    /// Refuses a complete witness set whose inventories cannot carry verification: a truncated inventory, from which the
    /// expected results cannot be derived, or registered link base aliases, whose stored spellings v1 neither emits nor
    /// proves. A stored spelling the classifier cannot read was already refused when its row arrived.
    /// </summary>
    /// <returns>The refusal, or <see langword="null"/> when the inventories are usable.</returns>
    public ReferenceCertificationOutcome.Refused? RefuseUnusable(ReferenceWitnessSet witnesses)
    {
        foreach (ShardDescriptor shard in Shards)
        {
            ShardDescriptor partner = witnesses.Partners[shard.Id];
            if (!inventory.Patients[shard.Id].Complete || !inventory.Observations[shard.Id].Complete)
            {
                step.Enter(ReferenceProbe.Budget, shard, partner);
                return step.Refuse(ReferenceProbe.Budget);
            }
        }

        if (Shards.FirstOrDefault(shard => shard.CanonicalLinkBaseAliases.Count > 0) is { } aliased)
        {
            step.Enter(ReferenceProbe.Aliases, aliased, witnesses.Partners[aliased.Id]);
            return step.Refuse(ReferenceProbe.Aliases);
        }

        return null;
    }

    // Every settlement passes here, so a cancellation that arrived during the work that reached it is never hidden behind it:
    // the caller's propagates, and once the run's deadline has passed the outcome is the budget bound for the same pair.
    private Settled Settle(ReferenceCertificationOutcome outcome, ShardDescriptor a, ShardDescriptor b, bool partial) =>
        new(DeadlinePassed() ? NotWithinBound(a, b, partial, listsRanOut: true) : outcome);

    // Whether the run's deadline has passed, so the decision must settle on the budget bound; the caller's own cancellation is
    // never taken for it and propagates.
    private bool DeadlinePassed()
    {
        caller.ThrowIfCancellationRequested();
        return token.IsCancellationRequested;
    }

    /// <summary>Gets how many owner pairs' Patient inventories this run has intersected: the work the deadline stops.</summary>
    internal int PairsIntersected { get; private set; }

    /// <summary>
    /// Every pair of owners, in the canonical order, with the Patient ids both inventories hold, in ordinal order. The run's
    /// deadline is observed before each pair is intersected: once it has passed, nothing more is intersected.
    /// </summary>
    /// <param name="collisions">Every pair, when every pair was intersected.</param>
    /// <param name="stopped">The pair the deadline stopped before, when it did.</param>
    /// <returns>Whether every pair was intersected.</returns>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    internal bool TryCollisions(out List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions, out (ShardDescriptor A, ShardDescriptor B) stopped)
    {
        collisions = [];
        stopped = default;
        for (int i = 0; i < Shards.Count; i++)
        {
            ShardDescriptor a = Shards[i];
            foreach (ShardDescriptor b in Shards.Skip(i + 1))
            {
                if (DeadlinePassed())
                {
                    stopped = (a, b);
                    return false;
                }

                PairsIntersected++;
                string[] ids = [.. inventory.Patients[a.Id].Rows.Select(r => r.Id).Intersect(inventory.Patients[b.Id].Rows.Select(r => r.Id), StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                collisions.Add((a, b, ids));
                Checkpoint?.Invoke("pair");
            }
        }

        return true;
    }

    // The owner a refusal, absence or bound about shard is reported against: the other side of its first required pair.
    private static ShardDescriptor PeerOf(ShardDescriptor shard, IReadOnlyList<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions)
    {
        (ShardDescriptor a, ShardDescriptor b, _) = collisions.First(pair => pair.A == shard || pair.B == shard);
        return a == shard ? b : a;
    }

    private bool PatientsComplete(ShardDescriptor shard) => inventory.Patients[shard.Id].Complete;

    // Only an owner whose Patient and Observation inventories were both read to their end proves a witness absent.
    private bool Conclusive(ShardDescriptor shard) => PatientsComplete(shard) && inventory.Observations[shard.Id].Complete;

    // Whether any inventory read so far for shard is a prefix.
    private bool Truncated(ShardDescriptor shard) =>
        !PatientsComplete(shard) || (inventory.Observations.TryGetValue(shard.Id, out ShardInventory? observations) && !observations.Complete);

    // No complete witness set within what was read, for a pair one of whose inventories is a prefix. The pair is reported
    // with its truncated owner first, and the bound that cut it: the run's budget when any read or coding index ran out,
    // otherwise the per-search row bound.
    private ReferenceCertificationOutcome.NotWithinBound NotWithinBound(ShardDescriptor a, ShardDescriptor b, bool partial, bool listsRanOut)
    {
        (ShardDescriptor owner, ShardDescriptor other) = !Truncated(a) && Truncated(b) ? (b, a) : (a, b);
        bool ranOut = listsRanOut || inventory.Patients.Values.Concat(inventory.Observations.Values).Any(listing => listing.End == InventoryEnd.Budget);
        return new ReferenceCertificationOutcome.NotWithinBound(owner, other, ranOut ? InventoryEnd.Budget : InventoryEnd.RowCap, partial);
    }

    // A present subject that is not a Reference with a string literal, or an Observation subject the gateway's classifier
    // cannot read (such as Patient/ with no id), is a contract failure as the row arrives, whatever a later read runs into,
    // never a row a prefix may quietly carry.
    private ReferenceRow Admit(ShardDescriptor shard, ResourceType type, ReferenceRow row) =>
        row.SubjectMalformed || (type == ObservationType && inventory.Meaning(shard, row).Ambiguous)
            ? throw new ShardFailureException(row.Entry.Key.Shard, ShardFailureReason.ContractViolation, null)
            : row;

    // Reads every owner's inventory of one type in the canonical shard-id order, so which owner a shared budget cuts short does
    // not depend on how the registry lists them. Rows are decoded as they arrive, so an undecodable row breaks the
    // contract even if the read later runs out. A read the run's budget or deadline cuts short keeps the rows it read as a
    // prefix, and every later read is a budget-cut empty prefix: nothing more can be sent. Any other failure, including a
    // contract violation, propagates.
    private async Task ReadInventoriesAsync(ResourceType type, Dictionary<ShardId, ShardInventory> inventories)
    {
        foreach (ShardDescriptor shard in Shards)
        {
            step.Enter(ReferenceProbe.Inventory, shard);
            var rows = new List<ReferenceRow>();
            if (_ranOut)
            {
                inventories[shard.Id] = new ShardInventory(rows, InventoryEnd.Budget);
                continue;
            }

            try
            {
                (_, bool complete) = await client.ReadAllAsync(
                    new ShardSearchRequest(shard.Id, type, [], 1, ShardSearchMethod.Get), entry => rows.Add(Admit(shard, type, ReferenceRow.Read(entry))), token).ConfigureAwait(false);
                inventories[shard.Id] = new ShardInventory(rows, complete ? InventoryEnd.Complete : InventoryEnd.RowCap);
            }
            catch (Exception exception) when (!caller.IsCancellationRequested && ReferenceProbeBudget.IsExhaustion(exception, token))
            {
                _ranOut = true;
                inventories[shard.Id] = new ShardInventory(rows, InventoryEnd.Budget);
            }
        }
    }

    // The witness set on owner around a Patient id the other owner also holds, or the first kind of witness the bounded
    // inventory does not supply.
    private (ReferenceWitness? Witness, string? Missing) FindCandidate(ShardDescriptor owner, ShardDescriptor other, string id)
    {
        if (!ResourceId.TryParse(id, out ResourceId? parsed))
        {
            return (null, "shared-patient");
        }

        List<ReferenceRow> observations = inventory.Observations[owner.Id].Rows;
        ResourceKey own = Key(owner, PatientType, parsed);
        ResourceKey foreign = Key(other, PatientType, parsed);
        ReferenceRow? relative = observations.FirstOrDefault(r => r.Subject == $"Patient/{id}");
        ReferenceRow? ownAbsolute = observations.FirstOrDefault(r => r.Subject == Registry.FullUrl(own));
        bool foreignAbsolute = observations.Any(r => r.Subject == Registry.FullUrl(foreign));
        string? name = inventory.Patients[owner.Id].Rows.First(r => r.Id == id).Name;
        string? missing = relative is null ? "relative"
            : ownAbsolute is null ? "own-absolute"
            : !foreignAbsolute ? "foreign-absolute"
            : !observations.Any(r => inventory.Meaning(owner, r) is { Ambiguous: false } meant && meant.Key != own && meant.Key != foreign) ? "negative-control"
            : inventory.Patients[owner.Id].Rows.All(r => r.Id == id) ? "other-patient"
            : name is null ? "patient-name"
            : null;
        return missing is not null
            ? (null, missing)
            : (new ReferenceWitness(owner, other, parsed, name!), null);
    }

    /// <summary>What <see cref="DiscoverAsync"/> concluded.</summary>
    internal abstract record Result;

    /// <summary>The run is settled without verification: absence of witnesses, or a refusal.</summary>
    /// <param name="Outcome">The outcome to report.</param>
    internal sealed record Settled(ReferenceCertificationOutcome Outcome) : Result;

    /// <summary>Every pair of owners has a complete witness set; from here every failure refuses the whole admission.</summary>
    /// <param name="Witnesses">The witnesses.</param>
    internal sealed record Found(ReferenceWitnessSet Witnesses) : Result;
}
