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
/// Observation per exact spelling (relative, its own absolute URL, the other owner's absolute URL), an unrelated control, two
/// codes each carried by a row without the other plus a row with neither, two further Patients, a named shared Patient, and a
/// cross-owner Observation whose id no other inventoried Observation shares; and on every owner outside the pair, a row
/// storing each pair owner's absolute URL for that id, since the served revinclude sends both keys there too. Every
/// combination is searched. Every source must also store references to Patients enough to draw a list of every base
/// shape it can be served (<see cref="ReferenceListPattern.Servable"/>) under every assignment of other owners to it (<see cref="ReferenceListPattern.Assignments"/>), arms sharing an id included, each arm with a row of its own and each arm whose id no other arm shares with a row naming that id under another base that the list leaves out (<see cref="ReferenceListPattern.Draw(IReadOnlyList{ResourceKey}, IReadOnlyList{ResourceKey}, IReadOnlyList{ShardId})"/>).</para>
/// <para><b>Proven absence versus a bound.</b> Every owner's inventory is read up to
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
    // Every witness set needs the shared Patient and two further Patients on each owner.
    private const int MinimumPatients = 3;

    private bool _ranOut;

    // Every owner, in the run's one canonical order.
    private IReadOnlyList<ShardDescriptor> Shards { get; } = InShardIdOrder(start.Descriptors);

    private ShardRegistry Registry => start.Registry;

    /// <summary>Reads the inventories and finds a complete witness set for every pair of owners, or settles the outcome.</summary>
    /// <returns><see cref="Found"/> with the witnesses, or <see cref="Settled"/> with absence or a bound.</returns>
    public async Task<Result> DiscoverAsync()
    {
        await ReadInventoriesAsync(PatientType, inventory.Patients).ConfigureAwait(false);
        var collisions = new List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)>();
        for (int i = 0; i < Shards.Count; i++)
        {
            ShardDescriptor a = Shards[i];
            foreach (ShardDescriptor b in Shards.Skip(i + 1))
            {
                string[] ids = [.. inventory.Patients[a.Id].Rows.Select(r => r.Id).Intersect(inventory.Patients[b.Id].Rows.Select(r => r.Id), StringComparer.Ordinal).Order(StringComparer.Ordinal)];
                collisions.Add((a, b, ids));
            }
        }

        // Every pair of owners must be witnessed, so one pair whose completed Patient inventories share no id proves the set
        // absent, whichever pair the registry lists first.
        if (collisions.FirstOrDefault(pair => pair.Ids.Length == 0 && PatientsComplete(pair.A) && PatientsComplete(pair.B)) is { A: { } lonelyA, B: { } lonelyB })
        {
            return new Settled(new ReferenceCertificationOutcome.NoWitnesses(lonelyA, lonelyB, "shared-patient"));
        }

        // An owner whose completed Patient inventory cannot hold the shared Patient and two others proves absence from the
        // Patient inventories alone: settled before any Observation is read, so no Observation failure can turn it cold.
        if (SmallPatientInventory(collisions) is { } small)
        {
            return new Settled(small);
        }

        // A pair whose Patient prefixes share no id cannot be witnessed within the bound; no Observation is read for it.
        if (collisions.FirstOrDefault(pair => pair.Ids.Length == 0) is { A: { } boundA, B: { } boundB })
        {
            return new Settled(NotWithinBound(boundA, boundB, partial: false, codesRanOut: false));
        }

        await ReadInventoriesAsync(ObservationType, inventory.Observations).ConfigureAwait(false);

        // Absence first, for every pair, from the inexpensive prerequisites in both directions: one owner ruling an id out
        // settles it, and no coding index is built until every pair has a candidate. Only an owner whose inventories were read
        // to their end rules anything out, and a pair's enumerated ids are all of them only when both Patient inventories
        // were: a prefix's unread tail could hold what is missing.
        var candidates = new List<(Candidate A, Candidate B)>();
        var unresolved = new List<(ShardDescriptor A, ShardDescriptor B)>();
        foreach ((ShardDescriptor a, ShardDescriptor b, string[] ids) in collisions)
        {
            (ShardDescriptor Owner, ShardDescriptor Other, string Missing)? incomplete = null;
            (Candidate A, Candidate B)? found = null;
            bool undecided = false;
            foreach (string id in ids)
            {
                (Candidate? ca, string? missingA) = FindCandidate(a, b, id);
                (Candidate? cb, string? missingB) = FindCandidate(b, a, id);
                if (ca is not null && cb is not null)
                {
                    // The served revinclude also sends this pair's two keys to every other owner, where both alternatives
                    // are foreign: each such owner needs a row naming each key, so a dropped arm returns another set. Every
                    // owner missing one is weighed: one read to its end proves the set absent whatever the registry lists
                    // before it.
                    var thirdParties = ThirdPartiesMissing(a, b, id);
                    if (thirdParties.Count == 0)
                    {
                        found = (ca, cb);
                        break;
                    }

                    if (thirdParties.FirstOrDefault(missing => Conclusive(missing.Owner)) is { Owner: not null } proven)
                    {
                        incomplete ??= (proven.Owner, proven.Unnamed, "third-party-foreign-absolute");
                    }
                    else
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

            if (found is { } pair)
            {
                candidates.Add(pair);
            }
            else if (!undecided && PatientsComplete(a) && PatientsComplete(b))
            {
                (ShardDescriptor owner, ShardDescriptor other, string missing) = incomplete ?? (a, b, "shared-patient");
                return new Settled(new ReferenceCertificationOutcome.NoWitnesses(owner, other, missing));
            }
            else
            {
                unresolved.Add((a, b));
            }
        }

        // Then each owner's code pair, which depends on neither the Patient id nor any other owner. Every owner is indexed
        // before anything is decided: an owner whose completed inventory has no qualifying pair proves the set absent whatever
        // the other owners' reads or indexes ran into.
        Dictionary<ShardId, CodeSearch> codes = Shards.ToDictionary(shard => shard.Id, shard => SearchCodes(inventory.Observations[shard.Id].Rows));
        if (Shards.FirstOrDefault(shard => codes[shard.Id].Outcome == CodeOutcome.Absent && inventory.Observations[shard.Id].Complete) is { } absent)
        {
            return new Settled(new ReferenceCertificationOutcome.NoWitnesses(absent, PeerOf(absent, collisions), "distinct-codes"));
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
            (ResourceKey[] own, ResourceKey[] foreign) = Referenced(shard);
            ShardId[] others = [.. Shards.Where(other => other != shard).Select(other => other.Id)];
            var drawn = new List<(ReferenceListPattern Pattern, ResourceKey[] Keys)>(patterns.Count);
            string? absentShape = null;
            bool undrawn = false;
            foreach (ReferenceListPattern pattern in patterns)
            {
                // Every concrete assignment of other owners, not one: a backend may treat a list under one owner's base
                // differently from the same shape under another's.
                foreach (IReadOnlyList<ShardId> assignment in pattern.Assignments(others))
                {
                    switch (pattern.Draw(own, foreign, assignment))
                    {
                        case (ReferenceListPattern.DrawOutcome.Found, { } keys):
                            drawn.Add((pattern, keys));
                            break;
                        case (ReferenceListPattern.DrawOutcome.Absent, _):
                            absentShape ??= pattern.Describe(assignment);
                            undrawn = true;
                            break;
                        default:
                            drawsRanOut = true;
                            undrawn = true;
                            break;
                    }
                }
            }

            if (absentShape is not null && Conclusive(shard))
            {
                return new Settled(new ReferenceCertificationOutcome.NoWitnesses(shard, PeerOf(shard, collisions), $"reference-list {absentShape}"));
            }

            if (undrawn)
            {
                unlisted ??= shard;
            }
            else
            {
                lists[shard.Id] = drawn;
            }
        }

        // Nothing proven absent, but no complete witness set within the bound either: the Patient view, reported as truncated,
        // and as the budget running out when a code or list search stopped at its own.
        bool codesRanOut = drawsRanOut || codes.Values.Any(search => search.Outcome == CodeOutcome.OverBudget);
        if (unresolved.FirstOrDefault() is { A: { } openA, B: { } openB })
        {
            return new Settled(NotWithinBound(openA, openB, partial: true, codesRanOut));
        }

        if (Shards.FirstOrDefault(shard => codes[shard.Id].Outcome != CodeOutcome.Found) is { } uncoded)
        {
            return new Settled(NotWithinBound(uncoded, PeerOf(uncoded, collisions), partial: true, codesRanOut));
        }

        if (unlisted is not null)
        {
            return new Settled(NotWithinBound(unlisted, PeerOf(unlisted, collisions), partial: true, codesRanOut));
        }

        List<(ReferenceWitness A, ReferenceWitness B)> witnesses =
            [.. candidates.Select(pair => (pair.A.Complete(codes[pair.A.Owner.Id].Pair), pair.B.Complete(codes[pair.B.Owner.Id].Pair)))];
        Dictionary<ShardId, ShardDescriptor> partners = [];
        foreach ((ReferenceWitness a, ReferenceWitness b) in witnesses)
        {
            partners.TryAdd(a.Owner.Id, b.Owner);
            partners.TryAdd(b.Owner.Id, a.Owner);
        }

        return new Found(new ReferenceWitnessSet(witnesses, partners, lists));
    }

    // The distinct Patients shard's inventoried rows name, as the gateway's classifier reads them, split into the shard's own
    // and other owners', each in canonical order: owner registry ordinal, then id.
    private (ResourceKey[] Own, ResourceKey[] Foreign) Referenced(ShardDescriptor shard)
    {
        ResourceKey[] named =
        [
            .. inventory.Observations[shard.Id].Rows
                .Select(row => inventory.Meaning(shard, row))
                .Where(meant => meant is { Ambiguous: false, Key: not null })
                .Select(meant => meant.Key!)
                .Distinct()
                .OrderBy(key => key.Shard.Value, StringComparer.Ordinal)
                .ThenBy(key => key.Id.Value, StringComparer.Ordinal),
        ];
        return ([.. named.Where(key => key.Shard == shard.Id)], [.. named.Where(key => key.Shard != shard.Id)]);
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

    // The owner a refusal, absence or bound about shard is reported against: the other side of its first required pair.
    private static ShardDescriptor PeerOf(ShardDescriptor shard, List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions)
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

    // An owner whose completed Patient inventory holds fewer than the shared Patient and two others can never hold a witness
    // set: proven absence for every pair it belongs to, decided from the Patient inventories before any Observation is read.
    private ReferenceCertificationOutcome.NoWitnesses? SmallPatientInventory(List<(ShardDescriptor A, ShardDescriptor B, string[] Ids)> collisions) =>
        Shards.FirstOrDefault(shard => PatientsComplete(shard) && inventory.Patients[shard.Id].Rows.Count < MinimumPatients) is { } small
            ? new ReferenceCertificationOutcome.NoWitnesses(small, PeerOf(small, collisions), "patient-alternatives")
            : null;

    // No complete witness set within what was read, for a pair one of whose inventories is a prefix. The pair is reported
    // with its truncated owner first, and the bound that cut it: the run's budget when any read or coding index ran out,
    // otherwise the per-search row bound.
    private ReferenceCertificationOutcome.NotWithinBound NotWithinBound(ShardDescriptor a, ShardDescriptor b, bool partial, bool codesRanOut)
    {
        (ShardDescriptor owner, ShardDescriptor other) = !Truncated(a) && Truncated(b) ? (b, a) : (a, b);
        bool ranOut = codesRanOut || inventory.Patients.Values.Concat(inventory.Observations.Values).Any(listing => listing.End == InventoryEnd.Budget);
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
    // Every owner outside the pair holding no row whose stored subject is exactly one of the pair's absolute URLs for id, each
    // with the first pair owner whose URL it lacks, in registry order; empty when every other owner can tell both arms apart.
    private List<(ShardDescriptor Owner, ShardDescriptor Unnamed)> ThirdPartiesMissing(ShardDescriptor a, ShardDescriptor b, string id)
    {
        ResourceId parsed = ResourceId.Parse(id);
        var missing = new List<(ShardDescriptor Owner, ShardDescriptor Unnamed)>();
        foreach (ShardDescriptor third in Shards.Where(shard => shard != a && shard != b))
        {
            if (new[] { a, b }.FirstOrDefault(named => !inventory.Observations[third.Id].Rows.Any(row => row.Subject == Registry.FullUrl(Key(named, PatientType, parsed)))) is { } unnamed)
            {
                missing.Add((third, unnamed));
            }
        }

        return missing;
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
    // the rows that carry it. Rows are indexed whole, in order, until the next row would pass the codings bound; what the
    // fully indexed rows prove stands, since an exclusive row or a row with neither stays so in the whole inventory. Only when
    // they prove nothing is a bound inconclusive: over budget, which the caller weighs against other owners' proven absence,
    // and absent only when every row was indexed. The run's deadline makes the search over budget; caller cancellation
    // propagates.
    private CodeSearch SearchCodes(List<ReferenceRow> observations)
    {
        var rowsByCode = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var order = new List<string>();
        int codings = 0;
        int indexed = 0;
        while (indexed < observations.Count && codings + observations[indexed].Codes.Length <= ReferenceProbeBudget.MaxCodings)
        {
            codings += observations[indexed].Codes.Length;
            foreach (string code in observations[indexed].Codes)
            {
                if (!rowsByCode.TryGetValue(code, out HashSet<int>? rows))
                {
                    rows = [];
                    rowsByCode.Add(code, rows);
                    order.Add(code);
                }

                rows.Add(indexed);
            }

            indexed++;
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
                    && withA.Count + withB.Count - withA.Count(withB.Contains) < indexed)
                {
                    return new CodeSearch(CodeOutcome.Found, (a, b));
                }
            }
        }

        return new CodeSearch(indexed < observations.Count ? CodeOutcome.OverBudget : CodeOutcome.Absent, default);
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
