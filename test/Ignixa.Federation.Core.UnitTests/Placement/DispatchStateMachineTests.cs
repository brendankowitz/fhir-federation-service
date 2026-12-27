using Ignixa.Federation.Core.Evidence;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Placement;
using Ignixa.Federation.Core.Shards;
using Shouldly;

namespace Ignixa.Federation.Core.UnitTests.Placement;

/// <summary>Checks <see cref="DispatchState"/> against the "Dispatch state machine" table in docs/vnext/write-placement.md.</summary>
public sealed class DispatchStateMachineTests
{
    private const string Claimed = EvidenceTransitions.Claimed;
    private const string Dispatched = EvidenceTransitions.Dispatched;
    private const string Unknown = EvidenceTransitions.Unknown;
    private const string Completed = EvidenceTransitions.Completed;
    private const string Resolved = EvidenceTransitions.Resolved;

    private static readonly string[] States = [Claimed, Dispatched, Unknown, Completed, Resolved];

    private static readonly string[] Methods =
    [
        nameof(DispatchState.Authorize),
        nameof(DispatchState.Complete),
        nameof(DispatchState.RecordUnknown),
        nameof(DispatchState.Resolve),
        nameof(DispatchState.ResolveLateApplied),
        nameof(DispatchState.ResolveNotSent),
    ];

    /// <summary>The legal edges of the documented table; every other (state, method) pair must throw.</summary>
    private static readonly Dictionary<(string From, string Method), string> Legal = new()
    {
        [(Claimed, nameof(DispatchState.Authorize))] = Dispatched,
        [(Dispatched, nameof(DispatchState.Complete))] = Completed,
        [(Dispatched, nameof(DispatchState.RecordUnknown))] = Unknown,
        [(Unknown, nameof(DispatchState.Resolve))] = Resolved,
        [(Unknown, nameof(DispatchState.ResolveLateApplied))] = Resolved,
        [(Unknown, nameof(DispatchState.ResolveNotSent))] = Resolved,
    };

    private static readonly ShardAlias East = ShardAlias.Parse("k7q2");
    private static readonly QualifiedIdentity X = new(East, ResourceType.Parse("Patient"), ResourceId.Parse("x"));
    private static readonly string Fingerprint = new('a', 64);
    private static readonly string LedgerKey = new('b', 64);
    private static readonly DispatchScope Scope = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
    private static readonly PermitBinding Authority = new(
        Scope, new DispatchEpoch(East, 1), ProcessIncarnation.New(), new BackendLineage(East, Guid.NewGuid(), 1), new string('f', 64));
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddHours(1);
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset After = Deadline.Add(Skew).AddTicks(1);

    public static TheoryData<string, string> Pairs()
    {
        var data = new TheoryData<string, string>();
        foreach (string state in States)
        {
            foreach (string method in Methods)
            {
                data.Add(state, method);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Transition_SucceedsExactlyOnTheDocumentedEdges(string from, string method)
    {
        var run = new Run();
        DispatchState state = run.At(from);
        Func<DispatchState> attempt = method switch
        {
            nameof(DispatchState.Authorize) => () => state.Authorize(new ClaimAuthorization(state, Authority, Fingerprint), Deadline),
            nameof(DispatchState.Complete) => () => state.Complete(run.Completion),
            nameof(DispatchState.RecordUnknown) => () => state.RecordUnknown(After, Skew),
            nameof(DispatchState.Resolve) => () => state.Resolve(Fence(), Evidence(DispatchFact.Applied)),
            nameof(DispatchState.ResolveLateApplied) => () => state.ResolveLateApplied(run.LateApplied),
            nameof(DispatchState.ResolveNotSent) => () => state.ResolveNotSent(NotSent(state, run.Holder)),
            _ => throw new ArgumentOutOfRangeException(nameof(method)),
        };

        if (Legal.TryGetValue((from, method), out string? to))
        {
            DispatchState next = attempt();
            next.Transition.ShouldBe(to);
            next.Binding.ShouldBeSameAs(state.Binding);
            next.Scope.ShouldBe(Scope);
        }
        else
        {
            Should.Throw<InvalidOperationException>(attempt);
        }

        state.Transition.ShouldBe(from);
    }

    /// <summary>
    /// Each row's DefinitelyNotApplied is the strongest one that method could be offered: the holder's NotSent on the
    /// locked read for Complete and ResolveLateApplied, and drained history on the same fence for Resolve.
    /// SucceededNoChange carries a backend-reported attribution.
    /// </summary>
    [Theory]
    [InlineData(nameof(DispatchState.Complete), nameof(DispatchFact.Applied), true)]
    [InlineData(nameof(DispatchState.Complete), nameof(DispatchFact.DefinitelyNotApplied), true)]
    [InlineData(nameof(DispatchState.Complete), nameof(DispatchFact.SucceededNoChange), true)]
    [InlineData(nameof(DispatchState.Complete), nameof(DispatchFact.Finished), false)]
    [InlineData(nameof(DispatchState.Resolve), nameof(DispatchFact.Applied), true)]
    [InlineData(nameof(DispatchState.Resolve), nameof(DispatchFact.DefinitelyNotApplied), true)]
    [InlineData(nameof(DispatchState.Resolve), nameof(DispatchFact.SucceededNoChange), false)]
    [InlineData(nameof(DispatchState.Resolve), nameof(DispatchFact.Finished), false)]
    [InlineData(nameof(DispatchState.ResolveLateApplied), nameof(DispatchFact.Applied), true)]
    [InlineData(nameof(DispatchState.ResolveLateApplied), nameof(DispatchFact.DefinitelyNotApplied), false)]
    [InlineData(nameof(DispatchState.ResolveLateApplied), nameof(DispatchFact.SucceededNoChange), false)]
    [InlineData(nameof(DispatchState.ResolveLateApplied), nameof(DispatchFact.Finished), false)]
    public void Outcome_OnlyTheDocumentedDefiniteOutcomesEndTheOperation(string method, string outcome, bool ends)
    {
        var run = new Run();
        DispatchFact fact = Enum.Parse<DispatchFact>(outcome);
        DispatchFenceProof fence = Fence();
        DispatchEvidence finished = Evidence(DispatchFact.Finished);
        DispatchEvidence OutcomeFor(DispatchState locked) => fact switch
        {
            DispatchFact.DefinitelyNotApplied when method == nameof(DispatchState.Resolve) =>
                new(Scope, fact, Fingerprint, WholeDispatchCertification.FromDrainedHistory(fence, locked, Fingerprint)),
            DispatchFact.DefinitelyNotApplied => NotSent(locked, run.Holder, finished).Outcome,
            DispatchFact.SucceededNoChange => new(Scope, fact, Fingerprint, null, NoOpAttribution.BackendReported, Fingerprint),
            _ => Evidence(fact),
        };

        Func<DispatchState> attempt = method switch
        {
            nameof(DispatchState.Complete) => () => run.Dispatched.Complete(
                new CompletionProof(run.Dispatched, run.Holder, finished, OutcomeFor(run.Dispatched))),
            nameof(DispatchState.Resolve) => () => run.Unknown.Resolve(fence, OutcomeFor(run.Unknown)),
            nameof(DispatchState.ResolveLateApplied) => () => run.Unknown.ResolveLateApplied(
                new LateAppliedProof(run.Unknown, run.Holder, finished, OutcomeFor(run.Unknown))),
            _ => throw new ArgumentOutOfRangeException(nameof(method)),
        };

        if (ends)
        {
            attempt().Blocks([X]).ShouldBeFalse();
        }
        else
        {
            Should.Throw<InvalidOperationException>(attempt);
        }
    }

    [Theory]
    [InlineData(Claimed, false)]
    [InlineData(Dispatched, true)]
    [InlineData(Unknown, true)]
    [InlineData(Completed, false)]
    [InlineData(Resolved, false)]
    public void Barrier_IsActiveExactlyInDispatchedAndUnknown(string state, bool active) =>
        new Run().At(state).Blocks([X]).ShouldBe(active);

    private static DispatchFenceProof Fence()
    {
        var fenceId = Guid.NewGuid();
        var procedure = new FenceProcedure(fenceId, Scope.ActivationId, [Authority.Epoch], [Authority.Incarnation]);
        var acknowledgement = new EgressAcknowledgement(
            fenceId, Authority.Incarnation, Authority.Epoch.Next(), [], [Scope.DispatchId], LedgerKey);
        return new(procedure, [acknowledgement], [], Fingerprint);
    }

    private static DispatchEvidence Evidence(DispatchFact fact) => new(Scope, fact, Fingerprint);

    // The live holder's NotSent on this locked read; its constructor refuses a read that is not Dispatched or Unknown.
    private static NotSentProof NotSent(DispatchState locked, ConsumedCapability holder) =>
        NotSent(locked, holder, Evidence(DispatchFact.Finished));

    // Complete accepts the NotSent only beside the same Finished record the proof was built with.
    private static NotSentProof NotSent(DispatchState locked, ConsumedCapability holder, DispatchEvidence finished) =>
        new(locked, holder, finished, Fingerprint, NotSentReason.FenceClosed);

    /// <summary>One operation driven through every state by its live holder, with each step's valid proof.</summary>
    private sealed class Run
    {
        public Run()
        {
            Claimed = new DispatchState(
                new AdmissionBinding(LedgerKey, Scope.AdmissionId, Fingerprint, new(East, 1, 3), DispatchInteraction.Update, [X]));
            var authorization = new ClaimAuthorization(Claimed, Authority, Fingerprint);
            Dispatched = Claimed.Authorize(authorization, Deadline);
            Holder = authorization.Permit.Consume(new string('d', 64));
            Completion = new CompletionProof(Dispatched, Holder, Evidence(DispatchFact.Finished), Evidence(DispatchFact.Applied));
            Unknown = Dispatched.RecordUnknown(After, Skew);
            LateApplied = new LateAppliedProof(Unknown, Holder, Evidence(DispatchFact.Finished), Evidence(DispatchFact.Applied));
            Completed = Dispatched.Complete(Completion);
            Resolved = Unknown.Resolve(Fence(), Evidence(DispatchFact.Applied));
        }

        public DispatchState Claimed { get; }
        public DispatchState Dispatched { get; }
        public DispatchState Unknown { get; }
        public DispatchState Completed { get; }
        public DispatchState Resolved { get; }
        public ConsumedCapability Holder { get; }
        public CompletionProof Completion { get; }
        public LateAppliedProof LateApplied { get; }

        public DispatchState At(string state) => state switch
        {
            EvidenceTransitions.Claimed => Claimed,
            EvidenceTransitions.Dispatched => Dispatched,
            EvidenceTransitions.Unknown => Unknown,
            EvidenceTransitions.Completed => Completed,
            EvidenceTransitions.Resolved => Resolved,
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
    }
}
