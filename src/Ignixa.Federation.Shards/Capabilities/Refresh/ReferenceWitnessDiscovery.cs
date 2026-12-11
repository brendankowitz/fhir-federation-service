using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Shards;
using static Ignixa.Federation.Shards.Capabilities.Refresh.ReferencePathTerms;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// Finds the witnesses of a reference certification run in the owners' bounded inventories, or settles that there are none.
/// </summary>
/// <remarks>
/// <para>For each pair of owners it looks for a shared Patient id (ordinal) for which the inventory holds, on each owner, an
/// Observation per exact spelling (relative, its own absolute URL, the other owner's absolute URL), an unrelated control, two
/// codes each carried by a row without the other plus a row with neither, two further Patients, a named shared Patient, and a
/// cross-owner Observation whose id no other inventoried Observation shares. Every combination is searched.</para>
/// <para><b>Absence before refusal.</b> Absence of a complete set for any required pair, proven by any owner already read,
/// settles the Patient view in any registry order. The inexpensive prerequisites of every pair are checked in both directions
/// before any coding index is built; each read owner's code search is bounded. An inventory read or index that runs out of
/// budget refuses only when nothing read proves absence. A malformed or undecodable inventory page, an oversized page or a
/// repeated row or cursor is a contract failure, never absence.</para>
/// </remarks>
internal sealed class ReferenceWitnessDiscovery(
    ShardCapabilitySnapshot start,
    ReferenceProbeClient client,
    ReferenceInventory inventory,
    ReferenceStep step,
    CancellationToken caller,
    CancellationToken token)
{
    private IReadOnlyList<ShardDescriptor> Shards => start.Descriptors;

    private ShardRegistry Registry => start.Registry;

    /// <summary>Reads the inventories and finds a complete witness set for every pair of owners, or settles the outcome.</summary>
    /// <returns><see cref="Found"/> with the witnesses, or <see cref="Settled"/> with absence or a refusal.</returns>
    public async Task<Result> DiscoverAsync()
    {
        // An inventory that exhausts the run's budget is not read, but what the inventories already read prove still
        // settles the fallback: only with no absence proven does the exhaustion refuse.
        ShardDescriptor? exhausted = await ReadInventoriesAsync(PatientType, inventory.Patients).ConfigureAwait(false);

        // No Patient id held by two owners within the inventory: nothing to witness, so nothing is refused.
        var collisions = new List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)>();
        foreach (ShardDescriptor a in Shards.Where(s => inventory.Patients.ContainsKey(s.Id)))
        {
            foreach (ShardDescriptor b in Shards.Where(b => b.Ordinal > a.Ordinal && inventory.Patients.ContainsKey(b.Id)))
            {
                string[] ids = [.. inventory.Patients[a.Id].Rows.Select(r => r.Id).Intersect(inventory.Patients[b.Id].Rows.Select(r => r.Id), StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                collisions.Add((a, b, ids));
            }
        }

        if (exhausted is null && collisions.All(pair => pair.Ids.Length == 0))
        {
            return new Settled(new ReferenceCertificationOutcome.NoCandidates("no Patient id is held by two shards within the bounded inventory"));
        }

        // Every pair of owners must be witnessed, so one pair without a shared Patient id already proves the set absent,
        // whichever pair the registry lists first; after an exhausted read, only if both of its inventories were completed.
        if (collisions.FirstOrDefault(pair => pair.Ids.Length == 0
                && (exhausted is null || (inventory.Patients[pair.A.Id].Complete && inventory.Patients[pair.B.Id].Complete))) is { A: { } lonelyA, B: { } lonelyB })
        {
            return new Settled(new ReferenceCertificationOutcome.IncompleteWitnesses(lonelyA, lonelyB, "shared-patient"));
        }

        if (exhausted is not null)
        {
            step.Enter(ReferenceProbe.Budget, exhausted, Shards.First(shard => shard != exhausted));
            return new Settled(step.Refuse(ReferenceProbe.Budget));
        }

        // The Observation inventory comes before any Observation probe: only a complete witness set makes a candidate. A
        // truncated inventory is absence when it holds no complete set; a malformed one is a contract failure.
        exhausted = await ReadInventoriesAsync(ObservationType, inventory.Observations).ConfigureAwait(false);
        bool recovering = exhausted is not null;

        // Absence first, for every pair, from the inexpensive prerequisites in both directions: one owner ruling an id out
        // settles it, and no coding index is built until every pair has a candidate. An owner whose inventory was read
        // proves an id absent on its own: an unread inventory could only add a clash, never a missing witness.
        var candidates = new List<(Candidate A, Candidate B)>();
        foreach ((ShardDescriptor a, ShardDescriptor b, string[] ids) in collisions)
        {
            (ShardDescriptor Owner, ShardDescriptor Other, string Missing)? incomplete = null;
            (Candidate A, Candidate B)? found = null;
            bool undecided = false;
            foreach (string id in ids)
            {
                (Candidate? ca, string? missingA) = inventory.Observations.ContainsKey(a.Id) ? FindCandidate(a, b, id) : (null, null);
                (Candidate? cb, string? missingB) = inventory.Observations.ContainsKey(b.Id) ? FindCandidate(b, a, id) : (null, null);
                if (ca is not null && cb is not null)
                {
                    found = (ca, cb);
                    break;
                }

                missingA = missingA is not null && Conclusive(a, recovering) ? missingA : null;
                missingB = missingB is not null && Conclusive(b, recovering) ? missingB : null;

                if (missingA is null && missingB is null)
                {
                    undecided = true;
                    continue;
                }

                incomplete ??= missingA is not null ? (a, b, missingA) : (b, a, missingB!);
            }

            // After an exhausted read, the enumerated collisions rule the pair out only when both Patient inventories were
            // completed: a row-capped one's unread tail could hold another shared id with complete witnesses.
            bool enumerated = !recovering || (inventory.Patients[a.Id].Complete && inventory.Patients[b.Id].Complete);
            if (found is { } pair)
            {
                candidates.Add(pair);
            }
            else if (!undecided && enumerated)
            {
                (ShardDescriptor owner, ShardDescriptor other, string missing) = incomplete ?? (a, b, "shared-patient");
                return new Settled(new ReferenceCertificationOutcome.IncompleteWitnesses(owner, other, missing));
            }
        }

        // Then each read owner's code pair, which depends on neither the Patient id nor any other owner, so a completed
        // inventory settles it even when another owner's read exhausted the budget. Every read owner is indexed before
        // anything is decided: an owner proven to have no qualifying pair settles the fallback whatever the other owners'
        // reads or indexes ran into; only with no absence proven does an exhausted read or index refuse, naming that owner.
        Dictionary<ShardId, CodeSearch> codes = Shards.Where(shard => inventory.Observations.ContainsKey(shard.Id))
            .ToDictionary(shard => shard.Id, shard => SearchCodes(inventory.Observations[shard.Id].Rows));
        if (Shards.FirstOrDefault(shard => codes.TryGetValue(shard.Id, out CodeSearch search) && search.Outcome == CodeOutcome.Absent
                && Conclusive(shard, recovering, codesOnly: true)) is { } absent)
        {
            return new Settled(new ReferenceCertificationOutcome.IncompleteWitnesses(absent, PeerOf(absent, collisions), "distinct-codes"));
        }

        if (exhausted is not null)
        {
            step.Enter(ReferenceProbe.Budget, exhausted, PeerOf(exhausted, collisions));
            return new Settled(step.Refuse(ReferenceProbe.Budget));
        }

        if (Shards.FirstOrDefault(shard => codes[shard.Id].Outcome == CodeOutcome.OverBudget) is { } overflowing)
        {
            step.Enter(ReferenceProbe.Budget, overflowing, PeerOf(overflowing, collisions));
            return new Settled(step.Refuse(ReferenceProbe.Budget));
        }

        List<(ReferenceWitness A, ReferenceWitness B)> witnesses =
            [.. candidates.Select(pair => (pair.A.Complete(codes[pair.A.Owner.Id].Pair), pair.B.Complete(codes[pair.B.Owner.Id].Pair)))];
        Dictionary<ShardId, ShardDescriptor> partners = [];
        foreach ((ReferenceWitness a, ReferenceWitness b) in witnesses)
        {
            partners.TryAdd(a.Owner.Id, b.Owner);
            partners.TryAdd(b.Owner.Id, a.Owner);
        }

        return new Found(new ReferenceWitnessSet(witnesses, partners));
    }

    /// <summary>
    /// Refuses a complete witness set whose inventories cannot carry verification: a truncated inventory, a stored spelling
    /// the classifier cannot read, or registered link base aliases, whose stored spellings v1 neither emits nor proves.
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

            if (inventory.Observations[shard.Id].Rows.Any(row => inventory.Meaning(shard, row).Ambiguous))
            {
                step.Enter(ReferenceProbe.Inventory, shard, partner);
                return step.Refuse(ReferenceProbe.Inventory);
            }
        }

        if (Shards.FirstOrDefault(shard => shard.CanonicalLinkBaseAliases.Count > 0) is { } aliased)
        {
            step.Enter(ReferenceProbe.Aliases, aliased, witnesses.Partners[aliased.Id]);
            return step.Refuse(ReferenceProbe.Aliases);
        }

        return null;
    }

    // Reading an owner's whole bounded Patient and Observation inventories proves absence on its own. On the recovery path,
    // after another owner's read exhausted the budget, only completed inventories do: a row-capped one's unread tail could
    // still hold what is missing, and nothing else will be read to settle it.
    private bool Conclusive(ShardDescriptor shard, bool recovering, bool codesOnly = false) =>
        !recovering
        || (inventory.Observations[shard.Id].Complete && (codesOnly || inventory.Patients[shard.Id].Complete));

    // The owner a refusal or absence about shard is reported against: the other side of its first required pair.
    private static ShardDescriptor PeerOf(ShardDescriptor shard, List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions)
    {
        (ShardDescriptor a, ShardDescriptor b, _) = collisions.First(pair => pair.A == shard || pair.B == shard);
        return a == shard ? b : a;
    }

    // Reads every owner's inventory of one type in registry order, stopping at the first owner whose read exhausts the run's
    // budget, which it returns; the inventories read before it stay. A contract failure still propagates.
    private async Task<ShardDescriptor?> ReadInventoriesAsync(ResourceType type, Dictionary<ShardId, ShardInventory> inventories)
    {
        foreach (ShardDescriptor shard in Shards)
        {
            step.Enter(ReferenceProbe.Inventory, shard);
            try
            {
                // Each row is decoded as it arrives: an undecodable row breaks the contract even if the read later runs out.
                var rows = new List<ReferenceRow>();
                (_, bool complete) = await client.ReadAllAsync(
                    new ShardSearchRequest(shard.Id, type, [], 1, ShardSearchMethod.Get), entry => rows.Add(ReferenceRow.Read(entry)), token).ConfigureAwait(false);
                inventories[shard.Id] = new ShardInventory(rows, complete);
            }
            catch (Exception exception) when (!caller.IsCancellationRequested && ReferenceProbeBudget.IsExhaustion(exception, token))
            {
                return shard;
            }
        }

        return null;
    }

    // The witness set on owner around a Patient id the other owner also holds, short of its code pair, searching every
    // combination of the bounded inventory, or the first kind of witness no combination supplies.
    private (Candidate? Candidate, string? Missing) FindCandidate(ShardDescriptor owner, ShardDescriptor other, string id)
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
        ReferenceRow[] foreignAbsolute = [.. observations.Where(r => r.Subject == Registry.FullUrl(foreign))];

        // The reverse-chain terminal must select the cross-owner witness alone, so its id must be unique on every owner.
        ReferenceRow? uniqueForeign = foreignAbsolute.FirstOrDefault(r => inventory.Observations.Values.Sum(listing => listing.Rows.Count(o => o.Id == r.Id)) == 1);
        ReferenceRow[] patients = [.. inventory.Patients[owner.Id].Rows.Where(r => r.Id != id)];
        string? name = inventory.Patients[owner.Id].Rows.First(r => r.Id == id).Name;
        string? missing = relative is null ? "relative"
            : ownAbsolute is null ? "own-absolute"
            : foreignAbsolute.Length == 0 ? "foreign-absolute"
            : !observations.Any(r => inventory.Meaning(owner, r) is { Ambiguous: false } meant && meant.Key != own && meant.Key != foreign) ? "negative-control"
            : patients.Length < 2 ? "patient-alternatives"
            : name is null ? "patient-name"
            : uniqueForeign is null ? "unique-cross-owner-observation"
            : null;
        return missing is not null
            ? (null, missing)
            : (new Candidate(owner, other, parsed, relative!, uniqueForeign!, ResourceId.Parse(patients[0].Id), name!), null);
    }

    // Two codes whose OR proves both arms: a row carries the first without the second, a row the second without the first,
    // and a row neither, so an owner that drops either arm, or the filter, returns another set. Each code is indexed once by
    // the rows that carry it. The codings read are bounded and the run's deadline is observed; either limit makes the
    // outcome over budget, which the caller weighs against other owners' proven absence. Caller cancellation propagates.
    private CodeSearch SearchCodes(List<ReferenceRow> observations)
    {
        var rowsByCode = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var order = new List<string>();
        int codings = 0;
        for (int row = 0; row < observations.Count; row++)
        {
            foreach (string code in observations[row].Codes)
            {
                if (++codings > ReferenceProbeBudget.MaxCodings)
                {
                    return new CodeSearch(CodeOutcome.OverBudget, default);
                }

                if (!rowsByCode.TryGetValue(code, out HashSet<int>? rows))
                {
                    rows = [];
                    rowsByCode.Add(code, rows);
                    order.Add(code);
                }

                rows.Add(row);
            }
        }

        foreach (string a in order)
        {
            if (token.IsCancellationRequested)
            {
                caller.ThrowIfCancellationRequested();
                return new CodeSearch(CodeOutcome.OverBudget, default);
            }

            HashSet<int> withA = rowsByCode[a];
            foreach (string b in order)
            {
                HashSet<int> withB = rowsByCode[b];
                if (!ReferenceEquals(withA, withB)
                    && !withA.IsSubsetOf(withB)
                    && !withB.IsSubsetOf(withA)
                    && withA.Count + withB.Count - withA.Count(withB.Contains) < observations.Count)
                {
                    return new CodeSearch(CodeOutcome.Found, (a, b));
                }
            }
        }

        return new CodeSearch(CodeOutcome.Absent, default);
    }

    /// <summary>What <see cref="DiscoverAsync"/> concluded.</summary>
    internal abstract record Result;

    /// <summary>The run is settled without verification: absence of witnesses, or a refusal.</summary>
    /// <param name="Outcome">The outcome to report.</param>
    internal sealed record Settled(ReferenceCertificationOutcome Outcome) : Result;

    /// <summary>Every pair of owners has a complete witness set; from here every failure refuses the whole admission.</summary>
    /// <param name="Witnesses">The witnesses.</param>
    internal sealed record Found(ReferenceWitnessSet Witnesses) : Result;

    /// <summary>Every witness on <see cref="Owner"/> but the code pair, which is indexed only once every pair is this far.</summary>
    private sealed record Candidate(
        ShardDescriptor Owner,
        ShardDescriptor Other,
        ResourceId Id,
        ReferenceRow Relative,
        ReferenceRow Foreign,
        ResourceId OtherPatient,
        string Name)
    {
        public ReferenceWitness Complete((string A, string B) codes) => new(Owner, Other, Id, Relative, Foreign, codes.A, codes.B, OtherPatient, Name);
    }

    /// <summary>What one owner's code-pair search established.</summary>
    private enum CodeOutcome
    {
        /// <summary>A qualifying pair was found.</summary>
        Found,

        /// <summary>The bounded inventory holds no qualifying pair: the witness set is proven absent.</summary>
        Absent,

        /// <summary>The coding or deadline budget ran out before the search could decide.</summary>
        OverBudget,
    }

    /// <summary>One owner's code-pair search: its outcome and, when found, the pair.</summary>
    private readonly record struct CodeSearch(CodeOutcome Outcome, (string A, string B) Pair);
}
