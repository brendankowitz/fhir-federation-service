using System.Collections.Immutable;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution.Counts;
using Ignixa.Federation.Core.Execution.Includes;
using Ignixa.Federation.Core.Execution.ReverseChains;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Federation.Shards.Http;
using static Ignixa.Federation.Shards.Capabilities.Refresh.ReferencePathTerms;

namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The token-arity stage of a reference certification run, after the reference view is certified: it widens that view to the
/// full view (token OR lists of up to <see cref="ReferencePathTerms.MaxTokenAlternatives"/> arms, <c>_include</c> of the typed
/// subject and the distributed <c>_has</c>) only when every owner proves every token parameter's lists arm by arm.
/// </summary>
/// <remarks>
/// <para><b>Precedence.</b> As the reference stage's, on the same budget, deadline and inventories, which are complete by now.
/// Without the typed include, or the untyped one that covers it (<see cref="ReferencePathTerms.QualifiesForTypedInclude"/>),
/// declared on every shard there is no candidate; without a complete token witness set
/// (<see cref="TokenListRule"/>) on every owner for every parameter in <see cref="TokenParameter.All"/>, and a reverse-chain
/// terminal for every reference witness, the witnesses are missing; once the deadline has passed before they are all found,
/// they are not within the bound. Each keeps the reference view, saying why, and sends nothing. Once every witness is found,
/// every probe must pass or the run is refused: a dropped, ignored or extra arm, an include or reverse chain that does not
/// resolve exactly, a full view that does not plan, or the budget running out.</para>
/// <para><b>Probes.</b> On every owner, in shard-id order, each parameter's arms are sent as OR lists of one to
/// <see cref="TokenListRule.Arms"/> arms, each prefix in both comma spellings the gateway sends (a raw comma, as include
/// fetches and most clients send it, and <c>%2C</c>, as a generated reverse-chain list is sent), and each must return exactly
/// the inventoried rows matching an arm, page by page. The one-longer list is the control: an owner that drops its last arm
/// or honours fewer arms than that returns another set. Then, per witness pair and in both directions, the gateway's own
/// include resolver over the relative and cross-owner witnesses, and its reverse-chain resolver on a cross-owner witness's
/// id whose exact target set is known and within the bound, against the full view; any refusal of either fails it.</para>
/// <para><b>Privacy.</b> Nothing is logged here; a refusal names its step and owners.</para>
/// </remarks>
internal sealed class TokenArityCertification(
    MultiShardHttpClient router,
    ReferenceProbeClient client,
    ShardCapabilitySnapshot start,
    ReferenceInventory inventory,
    ReferenceStep step,
    CancellationToken caller,
    CancellationToken token)
{
    /// <summary>The most includes and fetches the include probe allows: two subjects need two.</summary>
    private const int IncludeLimit = 16;

    // Every owner, in the run's one canonical order.
    private IReadOnlyList<ShardDescriptor> Shards { get; } = InShardIdOrder(start.Descriptors);

    private ShardRegistry Registry => start.Registry;

    /// <summary>Widens a certified reference view to the full view, keeps it with the reason, or refuses.</summary>
    /// <param name="reference">The certified reference view.</param>
    /// <param name="witnesses">The reference witnesses it was certified from.</param>
    /// <returns>
    /// The full view certified; <paramref name="reference"/> with <see cref="ReferenceCertificationOutcome.Certified.Narrowed"/>
    /// set; or a refusal.
    /// </returns>
    public async Task<ReferenceCertificationOutcome> RunAsync(ReferenceCertificationOutcome.Certified reference, ReferenceWitnessSet witnesses)
    {
        if (!Shards.All(QualifiesForTheInclude))
        {
            // Settled like discovery: the caller's cancellation first, then a passed deadline is the budget bound.
            ShardDescriptor first = Shards[0];
            return reference with
            {
                Narrowed = DeadlinePassed()
                    ? Bound((first, witnesses.Partners[first.Id]))
                    : new ReferenceCertificationOutcome.NoCandidates($"not every shard declares the {IncludeTyped} or {IncludeUntyped} include"),
            };
        }

        (Dictionary<ShardId, TokenListWitness[]>? lists, Dictionary<ReferenceWitness, string>? terminals, ReferenceCertificationOutcome? missing) = Discover(witnesses);
        if (missing is not null)
        {
            return reference with { Narrowed = missing };
        }

        if (!PrototypeReferenceCertification.TryCreateView(start, full: true, out SearchCapabilities? view))
        {
            (ReferenceWitness first, _) = witnesses.Pairs[0];
            step.Enter(ReferenceProbe.ViewPlanning, first.Owner, first.Other);
            return step.Refuse(ReferenceProbe.ViewPlanning);
        }

        foreach (ShardDescriptor shard in Shards)
        {
            step.Enter(ReferenceProbe.TokenAlternatives, shard, witnesses.Partners[shard.Id]);
            foreach (TokenListWitness list in lists![shard.Id])
            {
                if (!await TokenListsAsync(list).ConfigureAwait(false))
                {
                    return step.Refuse();
                }
            }
        }

        var planner = new SearchPlanner(view, new ChainResolutionOptions(), new LimitOptions());
        foreach ((ReferenceWitness a, ReferenceWitness b) in witnesses.Pairs)
        {
            foreach (ReferenceWitness w in new[] { a, b })
            {
                step.Enter(ReferenceProbe.Include, w.Owner, w.Other);
                if (!await IncludeAsync(planner, view, w).ConfigureAwait(false))
                {
                    return step.Refuse();
                }

                step.Enter(ReferenceProbe.ReverseChain, w.Owner, w.Other);
                if (!await ReverseChainAsync(planner, view, w, terminals![w]).ConfigureAwait(false))
                {
                    return step.Refuse();
                }
            }
        }

        token.ThrowIfCancellationRequested();
        return new ReferenceCertificationOutcome.Certified(view, witnesses.Partners);
    }

    // Whether the shard explicitly declares the typed include or the untyped one that covers it.
    private bool QualifiesForTheInclude(ShardDescriptor shard) =>
        start.Shards[shard.Id].Evidence!.SearchableResources[ObservationType].Includes.Any(include => QualifiesForTypedInclude(include.Value));

    /// <summary>
    /// Every owner's token witnesses and every reference witness's reverse-chain terminal, from the complete inventories and
    /// with no I/O, or the first thing missing in the run's order: <see cref="ReferenceCertificationOutcome.NoWitnesses"/>, or
    /// <see cref="ReferenceCertificationOutcome.NotWithinBound"/> once the run's deadline has passed. The linked token is observed
    /// throughout the searches, at every owner, parameter, witness and terminal candidate, and every settlement, the witnesses
    /// found included, observes the caller's cancellation first (it propagates) and the deadline second (the budget bound), so
    /// an expiry during the last search is never reported as absence or handed to verification.
    /// </summary>
    internal (Dictionary<ShardId, TokenListWitness[]>? Lists, Dictionary<ReferenceWitness, string>? Terminals, ReferenceCertificationOutcome? Missing) Discover(
        ReferenceWitnessSet witnesses)
    {
        // The pair a deadline stopping discovery is reported against: the owner and partner, or witness, being searched.
        (ShardDescriptor A, ShardDescriptor B) current = (Shards[0], witnesses.Partners[Shards[0].Id]);
        try
        {
            var lists = new Dictionary<ShardId, TokenListWitness[]>();
            foreach (ShardDescriptor shard in Shards)
            {
                current = (shard, witnesses.Partners[shard.Id]);
                var found = new List<TokenListWitness>(TokenParameter.All.Length);
                foreach (TokenParameter parameter in TokenParameter.All)
                {
                    token.ThrowIfCancellationRequested();
                    TokenSelection selection = TokenListRule.Select(Values(shard, parameter), TokenListRule.Arms, token);
                    if (selection.Arms is not { } witnessed)
                    {
                        // An exhaustive miss over the complete inventory proves the witness absent; a search stopped at its work
                        // bound proves nothing, and says so.
                        ReferenceCertificationOutcome missing = selection.Bounded
                            ? new ReferenceCertificationOutcome.NotSelected(current.A, current.B, parameter.Label)
                            : new ReferenceCertificationOutcome.NoWitnesses(current.A, current.B, parameter.Label);
                        return Settle(missing, current);
                    }

                    found.Add(new TokenListWitness(shard, parameter, witnessed));
                }

                lists[shard.Id] = [.. found];
            }

            // Built once and reused by every witness: the case indexes of every owner's Patient ids and of every Observation id,
            // and every owner's Observations by id.
            Dictionary<ShardId, TokenListRule.CaseIndex?> patientIds = Shards.ToDictionary(shard => shard.Id, shard => TokenListRule.IndexOf(PatientIds(shard), token));
            TokenListRule.CaseIndex? observationIds = TokenListRule.IndexOf(
                [.. Shards.SelectMany(shard => inventory.Observations[shard.Id].Rows).Select(row => new TokenValues([row.Id], Irregular: false))], token);
            Dictionary<string, List<(ShardDescriptor Owner, ReferenceRow Row)>> byId = ObservationsById();
            var terminals = new Dictionary<ReferenceWitness, string>();
            foreach (ReferenceWitness w in witnesses.Pairs.SelectMany(pair => new[] { pair.A, pair.B }))
            {
                current = (w.Owner, w.Other);
                token.ThrowIfCancellationRequested();
                if (Terminal(w, observationIds, patientIds, byId) is not { } terminal)
                {
                    return Settle(new ReferenceCertificationOutcome.NoWitnesses(w.Owner, w.Other, "reverse-chain-terminal"), current);
                }

                // The include probe fetches the shared Patient from both owners by _id, so neither may hold a case variant of it.
                if (!new[] { w.Owner, w.Other }.All(owner => patientIds[owner.Id] is { } index && index.IsPlainAndUnambiguous(w.Id.Value)))
                {
                    return Settle(new ReferenceCertificationOutcome.NoWitnesses(w.Owner, w.Other, "include-subject"), current);
                }

                terminals[w] = terminal;
            }

            // The witnesses found settle like absence: a cancellation that arrived while they were built is observed first.
            var settled = Settle(null, current);
            return settled.Missing is not null ? settled : (lists, terminals, null);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            // The run's deadline stopped a search: the budget bound, never absence.
            return (null, null, Bound(current));
        }
    }

    // Every settlement of discovery passes here: the caller's cancellation propagates first, then a passed deadline replaces
    // the outcome (absence, or the witnesses found when it is null) with the budget bound for the same pair.
    private (Dictionary<ShardId, TokenListWitness[]>? Lists, Dictionary<ReferenceWitness, string>? Terminals, ReferenceCertificationOutcome? Missing) Settle(
        ReferenceCertificationOutcome? outcome, (ShardDescriptor A, ShardDescriptor B) pair) =>
        DeadlinePassed() ? (null, null, Bound(pair)) : (null, null, outcome);

    private static ReferenceCertificationOutcome.NotWithinBound Bound((ShardDescriptor A, ShardDescriptor B) pair) =>
        new(pair.A, pair.B, InventoryEnd.Budget, PartialWitnesses: true);

    // The id of the first Observation on the witness owner storing the other owner's absolute spelling of the shared Patient
    // whose id is plain and has no case variant on any owner, and whose rows name, on every owner, at most the token bound of
    // Patients, each one that owner's _id search can answer predictably: a terminal whose exact, served target set is known.
    // An id naming more Patients of one owner is no terminal, so the probe never has to tell a bound refusal from another.
    // The linked token is observed before every candidate. Null for none.
    private string? Terminal(
        ReferenceWitness w,
        TokenListRule.CaseIndex? observationIds,
        Dictionary<ShardId, TokenListRule.CaseIndex?> patientIds,
        Dictionary<string, List<(ShardDescriptor Owner, ReferenceRow Row)>> byId)
    {
        string foreign = Registry.FullUrl(Key(w.Other, PatientType, w.Id));
        foreach (ReferenceRow row in inventory.Observations[w.Owner.Id].Rows.Where(row => row.Subject == foreign))
        {
            Checkpoint?.Invoke("terminal");
            token.ThrowIfCancellationRequested();
            if (observationIds is { } ids && ids.IsPlainAndUnambiguous(row.Id)
                && TargetsIn(byId, row.Id).All(owner => owner.Value.Count <= MaxTokenAlternatives
                    && patientIds[owner.Key] is { } patients && owner.Value.All(patients.IsPlainAndUnambiguous)))
            {
                return row.Id;
            }
        }

        return null;
    }

    /// <summary>Gets or sets a test seam called at fixed points of discovery ("terminal" before each candidate); never set in production.</summary>
    internal Action<string>? Checkpoint { get; set; }

    // Every owner's Observations, by id (ordinal).
    private Dictionary<string, List<(ShardDescriptor Owner, ReferenceRow Row)>> ObservationsById()
    {
        var byId = new Dictionary<string, List<(ShardDescriptor Owner, ReferenceRow Row)>>(StringComparer.Ordinal);
        foreach (ShardDescriptor shard in Shards)
        {
            foreach (ReferenceRow row in inventory.Observations[shard.Id].Rows)
            {
                if (!byId.TryGetValue(row.Id, out List<(ShardDescriptor Owner, ReferenceRow Row)>? rows))
                {
                    byId[row.Id] = rows = [];
                }

                rows.Add((shard, row));
            }
        }

        return byId;
    }

    // The Patient ids, by owner, that every owner's Observations with this id name.
    private Dictionary<ShardId, HashSet<string>> Targets(string terminal) => TargetsIn(ObservationsById(), terminal);

    private Dictionary<ShardId, HashSet<string>> TargetsIn(Dictionary<string, List<(ShardDescriptor Owner, ReferenceRow Row)>> byId, string terminal) =>
        (byId.TryGetValue(terminal, out List<(ShardDescriptor Owner, ReferenceRow Row)>? rows) ? rows : [])
            .Select(found => inventory.Meaning(found.Owner, found.Row).Key)
            .OfType<ResourceKey>()
            .GroupBy(key => key.Shard)
            .ToDictionary(group => group.Key, group => group.Select(key => key.Id.Value).ToHashSet(StringComparer.Ordinal));

    private List<TokenValues> PatientIds(ShardDescriptor owner) => [.. inventory.Patients[owner.Id].Rows.Select(row => new TokenValues([row.Id], Irregular: false))];

    // Whether the run's deadline has passed; the caller's own cancellation propagates.
    private bool DeadlinePassed()
    {
        caller.ThrowIfCancellationRequested();
        return token.IsCancellationRequested;
    }

    private List<ReferenceRow> Rows(ShardDescriptor shard, TokenParameter parameter) =>
        parameter.Type == PatientType ? inventory.Patients[shard.Id].Rows : inventory.Observations[shard.Id].Rows;

    private List<TokenValues> Values(ShardDescriptor shard, TokenParameter parameter) => [.. Rows(shard, parameter).Select(parameter.Read)];

    // Every prefix of the witness's arms, one to Arms long, in both comma spellings, each answered exactly by the rows matching
    // one of its arms. Every prefix is held to the witness rule before it is sent.
    private async Task<bool> TokenListsAsync(TokenListWitness list)
    {
        List<ReferenceRow> rows = Rows(list.Owner, list.Parameter);
        List<TokenValues> values = [.. rows.Select(list.Parameter.Read)];
        for (int arity = 1; arity <= list.Arms.Length; arity++)
        {
            ImmutableArray<string> arms = list.Arms[..arity];
            if (!TokenListRule.IsWitnessed(arms, values, token))
            {
                return false;
            }

            List<ReferenceRow> expected = [.. rows.Where(row => TokenListRule.Matches(arms, list.Parameter.Read(row)))];
            string joined = string.Join(',', arms);
            ParameterOccurrence[] spellings = [new(list.Parameter.Code, joined), QueryRewriter.Encode(list.Parameter.Code, joined)];
            foreach (ParameterOccurrence spelling in spellings.Distinct())
            {
                ShardSearchRequest request = new(list.Owner.Id, list.Parameter.Type, [spelling], 1, ShardSearchMethod.Get);
                if (!ReferenceOperationVerification.Matches(await client.ExhaustAsync(request, token).ConfigureAwait(false), expected))
                {
                    return false;
                }
            }
        }

        return true;
    }

    // The gateway's include stage over the witness owner's relative and cross-owner witnesses: each subject is fetched by _id
    // from the owner its stored spelling names, at its inventoried version and body, and nothing else is.
    private async Task<bool> IncludeAsync(SearchPlanner planner, SearchCapabilities view, ReferenceWitness w)
    {
        if (TryPlan(planner, ObservationType, $"_include={IncludeTyped}") is not { } plan)
        {
            return false;
        }

        List<ReferenceRow> observations = inventory.Observations[w.Owner.Id].Rows;
        ResourceKey own = Key(w.Owner, PatientType, w.Id);
        ResourceKey foreign = Key(w.Other, PatientType, w.Id);
        ReferenceRow relative = observations.First(row => row.Subject == $"Patient/{w.Id.Value}");
        ReferenceRow crossOwner = observations.First(row => row.Subject == Registry.FullUrl(foreign));
        var resolver = new ForwardIncludeResolver(client, Registry, IncludeLimit, view.Specification, router.FitsSearchRequest);
        IncludeResult result = await resolver.ResolveAsync(
            [relative.Entry, crossOwner.Entry], [.. plan.Occurrences.Where(o => o.Kind == OccurrenceKind.Include)], Readable, IncludeLimit, token).ConfigureAwait(false);
        return result.Outcomes.Count == 0
            && ReferenceOperationVerification.Matches([.. result.Includes], [inventory.PatientRow(own), inventory.PatientRow(foreign)]);
    }

    // The gateway's distributed reverse chain on a cross-owner witness's id, whose target set discovery made sure is within the
    // bound: it must target exactly the owners of the Patients that every owner's Observations of that id name, each with
    // exactly their ids, and each target's _id search must return exactly those Patients. Any refusal fails the probe, whatever
    // its reason. Its call budget lets every owner's source rows reach the resolver's row limit, so a flooded answer is refused
    // by that limit rather than by the budget.
    private async Task<bool> ReverseChainAsync(SearchPlanner planner, SearchCapabilities view, ReferenceWitness w, string terminal)
    {
        if (TryPlan(planner, PatientType, $"_has:Observation:subject:_id={terminal}") is not { } plan)
        {
            return false;
        }

        Dictionary<ShardId, HashSet<string>> expected = Targets(terminal);
        var resolver = new ReverseChainResolver(
            client, view, new FederatedCountExecutor(client, view, PrototypeBackendCatalog.CountDialects(start.Descriptors), 1), router.FitsSearchRequest,
            ReferenceProbeBudget.MaxRowsPerSearch, ReferenceProbeBudget.MaxRowsPerSearch, 1, TimeSpan.FromSeconds(30));
        ReverseChainResolution resolution = await resolver.ResolveAsync(plan, Readable, ReferenceProbeBudget.MaxRowsPerSearch + Shards.Count, token).ConfigureAwait(false);
        if (resolution.Targets.Count != expected.Count)
        {
            return false;
        }

        foreach (ReverseChainTarget target in resolution.Targets)
        {
            if (!expected.TryGetValue(target.Shard, out HashSet<string>? ids)
                || !target.Replacements.Values.All(list => list.Split(',').ToHashSet(StringComparer.Ordinal).SetEquals(ids)))
            {
                return false;
            }

            ShardDescriptor owner = Shards.Single(shard => shard.Id == target.Shard);
            List<ReferenceRow> patients = [.. inventory.Patients[owner.Id].Rows.Where(row => ids.Contains(row.Id))];
            if (!ReferenceOperationVerification.Matches(await client.ExhaustAsync(target.Request(1), token).ConfigureAwait(false), patients))
            {
                return false;
            }
        }

        return true;
    }
}
