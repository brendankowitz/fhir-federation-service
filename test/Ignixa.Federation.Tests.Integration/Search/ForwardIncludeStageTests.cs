using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Ignixa.Federation.Api.Authorization;
using Ignixa.Federation.Api.Search;
using Ignixa.Federation.Core.Configuration;
using Ignixa.Federation.Core.Execution;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Federation.Core.Shards;
using Ignixa.Specification.ValueSets.Normative;
using Microsoft.AspNetCore.Authentication;
using Shouldly;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The request-local forward-include stage, driven with a really planned <c>_include</c> over the collision registry's two
/// shards (east, west). The scripted shards answer an <c>_id</c> search from a store, so an include appears only when the
/// stage asked the owning shard for it.
/// </summary>
public sealed class ForwardIncludeStageTests
{
    private const string Scheme = "Bearer";
    private const string WestBase = "https://fhir-west.example.org/";

    private static readonly ResourceType Patient = ResourceType.Parse("Patient");
    private static readonly SearchCapabilities View = Capabilities();

    [Fact]
    public void ANoIncludePlanHasNoStage()
    {
        ForwardIncludeStage.Create(Plan("_id=p1"), Access("Patient", "Organization")).ShouldBeNull();
    }

    [Fact]
    public async Task IncludesKeepTheirPhysicalIdentityOrderAndRawBytesAcrossShardsAndSameIds()
    {
        var shards = new ForwardIncludeShards();
        ShardEntry eastOrg = shards.Add("east", "Organization", "o1");
        ShardEntry westOrg = shards.Add("west", "Organization", "o1");
        ShardEntry westFar = shards.Add("west", "Organization", "o9");
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Organization");
        ShardEntry[] matches =
        [
            Match("east", "p1", Org("Organization/o1")),
            Match("west", "p2", Org("Organization/o1")),
            Match("east", "p3", Org(WestBase + "Organization/o9")),
        ];

        ForwardIncludePage page = await ResolveAsync(stage, shards, matches);

        page.Includes.Select(e => e.Key).ShouldBe([eastOrg.Key, westOrg.Key, westFar.Key]);
        page.Includes.Select(e => e.Resource.ToArray()).ShouldBe([eastOrg.Resource.ToArray(), westOrg.Resource.ToArray(), westFar.Resource.ToArray()]);
        page.Outcomes.ShouldBeEmpty();
        shards.Calls.ShouldBe(["east Organization?_id=o1", "west Organization?_id=o1,o9"]);
    }

    [Fact]
    public async Task ADeniedTargetTypeIsNeverFetchedAndIsReportedWithoutNamingIt()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Organization", "o1");
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient");

        ForwardIncludePage page = await ResolveAsync(stage, shards, [Match("east", "p1", Org("Organization/o1"))]);

        page.Includes.ShouldBeEmpty();
        shards.Calls.ShouldBeEmpty();
        page.Outcomes.Count.ShouldBe(1);
        Same(page.Outcomes[0], IncludeOutcomes.Suppressed);
        Text(page.Outcomes[0]).ShouldNotContain("Organization");
    }

    [Fact]
    public async Task ADeniedTypeStillYieldsSuppressedWhenThePageHasNoMatches()
    {
        var shards = new ForwardIncludeShards();
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient");

        ForwardIncludePage page = await ResolveAsync(stage, shards, []);

        page.Includes.ShouldBeEmpty();
        shards.Calls.ShouldBeEmpty();
        Same(page.Outcomes.ShouldHaveSingleItem(), IncludeOutcomes.Suppressed);
    }

    [Fact]
    public async Task ADeniedAndAnAuthorizedIncludeFetchOnlyTheAuthorizedOne()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Organization", "o1");
        ShardEntry doctor = shards.Add("east", "Practitioner", "d1");
        ForwardIncludeStage stage = Stage("_include=Patient:organization&_include=Patient:general-practitioner:Practitioner", "Patient", "Practitioner");

        ForwardIncludePage page = await ResolveAsync(stage, shards, [Match("east", "p1", Org("Organization/o1"), Doctor("Practitioner/d1"))]);

        page.Includes.Select(e => e.Key).ShouldBe([doctor.Key]);
        shards.Calls.ShouldBe(["east Practitioner?_id=d1"]);
        Same(page.Outcomes.ShouldHaveSingleItem(), IncludeOutcomes.Suppressed);
    }

    [Fact]
    public async Task SeveralDeniedPathsAreReportedAsOneSuppressedOutcome()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Organization", "o1");
        shards.Add("east", "Practitioner", "d1");
        ForwardIncludeStage stage = Stage("_include=Patient:organization&_include=Patient:general-practitioner:Practitioner", "Patient");

        ForwardIncludePage page = await ResolveAsync(stage, shards, [Match("east", "p1", Org("Organization/o1"), Doctor("Practitioner/d1"))]);

        page.Includes.ShouldBeEmpty();
        shards.Calls.ShouldBeEmpty();
        Same(page.Outcomes.ShouldHaveSingleItem(), IncludeOutcomes.Suppressed);
    }

    [Fact]
    public async Task VersionedReferencesOnSeveralPathsAreReportedAsOneWarning()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Organization", "o1");
        shards.Add("east", "Practitioner", "d1");
        ForwardIncludeStage stage = Stage(
            "_include=Patient:organization&_include=Patient:general-practitioner:Practitioner", "Patient", "Organization", "Practitioner");

        ForwardIncludePage page = await ResolveAsync(
            stage,
            shards,
            [Match("east", "p1", Org("Organization/o1/_history/2"), Doctor("Practitioner/d1/_history/1"))]);

        page.Includes.Count.ShouldBe(2);
        Same(page.Outcomes.ShouldHaveSingleItem(), IncludeOutcomes.VersionedReference);
    }

    [Fact]
    public async Task AVersionedReferenceIncludesTheCurrentVersionAndAddsOneWarning()
    {
        var shards = new ForwardIncludeShards();
        ShardEntry org = shards.Add("east", "Organization", "o1", version: "5");
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient", "Organization");

        ForwardIncludePage page = await ResolveAsync(
            stage,
            shards,
            [Match("east", "p1", Org("Organization/o1/_history/2")), Match("east", "p2", Org("Organization/o1/_history/3"))]);

        page.Includes.ShouldHaveSingleItem().VersionId.ShouldBe(org.VersionId);
        Same(page.Outcomes.ShouldHaveSingleItem(), IncludeOutcomes.VersionedReference);
        using JsonDocument outcome = JsonDocument.Parse(page.Outcomes[0]);
        JsonElement issue = outcome.RootElement.GetProperty("issue").EnumerateArray().Single();
        issue.GetProperty("severity").GetString().ShouldBe("warning");
        issue.GetProperty("code").GetString().ShouldBe("not-supported");
        Text(page.Outcomes[0]).ShouldNotContain("Organization");
    }

    [Fact]
    public async Task AMissingVersionedTargetIsAskedForIncludesNothingAndTheWarningDoesNotClaimResolution()
    {
        var shards = new ForwardIncludeShards();
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient", "Organization");

        ForwardIncludePage page = await ResolveAsync(stage, shards, [Match("east", "p1", Org("Organization/missing/_history/2"))]);

        shards.Calls.ShouldBe(["east Organization?_id=missing"]);
        page.Includes.ShouldBeEmpty();
        Same(page.Outcomes.ShouldHaveSingleItem(), IncludeOutcomes.VersionedReference);
        using JsonDocument outcome = JsonDocument.Parse(page.Outcomes[0]);
        JsonElement issue = outcome.RootElement.GetProperty("issue").EnumerateArray().Single();
        issue.GetProperty("severity").GetString().ShouldBe("warning");
        issue.GetProperty("code").GetString().ShouldBe("not-supported");
        string diagnostics = issue.GetProperty("diagnostics").GetString().ShouldNotBeNull();
        diagnostics.ShouldBe("Historical versions are not fetched. If the target is included, its current version is used.");
        diagnostics.ShouldNotContain("resolved");
    }

    [Fact]
    public async Task ExactlyFillingTheCapIsNotIncomplete()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Organization", "o1");
        shards.Add("east", "Organization", "o2");
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient", "Organization");

        ForwardIncludePage page = await ResolveAsync(
            stage,
            shards,
            [Match("east", "p1", Org("Organization/o1")), Match("east", "p2", Org("Organization/o2"))],
            cap: 2);

        page.Includes.Count.ShouldBe(2);
        page.Outcomes.ShouldBeEmpty();
    }

    [Fact]
    public async Task OneDistinctResourceBeyondTheCapKeepsTheCapAndAddsOneIncompleteOutcome()
    {
        var shards = new ForwardIncludeShards();
        ShardEntry first = shards.Add("east", "Organization", "o1");
        ShardEntry second = shards.Add("east", "Organization", "o2");
        shards.Add("east", "Organization", "o3");
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient", "Organization");

        ForwardIncludePage page = await ResolveAsync(
            stage,
            shards,
            [Match("east", "p1", Org("Organization/o1")), Match("east", "p2", Org("Organization/o2")), Match("east", "p3", Org("Organization/o3"))],
            cap: 2);

        page.Includes.Select(e => e.Key).ShouldBe([first.Key, second.Key]);
        Same(page.Outcomes.ShouldHaveSingleItem(), IncludeOutcomes.Incomplete);
    }

    [Fact]
    public async Task AllThreeOutcomesAreReportedSuppressedThenVersionedReferenceThenIncomplete()
    {
        // The resolver itself reports denied paths first, versioned references while discovering and truncation last, so
        // this order cannot be told apart from the resolver's own; the one-of-each part is proven by the multi-path cases.
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Practitioner", "d1");
        shards.Add("east", "Practitioner", "d2");
        ForwardIncludeStage stage = Stage("_include=Patient:organization&_include=Patient:general-practitioner:Practitioner", "Patient", "Practitioner");

        ForwardIncludePage page = await ResolveAsync(
            stage,
            shards,
            [Match("east", "p1", Org("Organization/o1"), Doctor("Practitioner/d1/_history/1")), Match("east", "p2", Org("Organization/o2"), Doctor("Practitioner/d2"))],
            cap: 1);

        page.Includes.Count.ShouldBe(1);
        page.Outcomes.Count.ShouldBe(3);
        Same(page.Outcomes[0], IncludeOutcomes.Suppressed);
        Same(page.Outcomes[1], IncludeOutcomes.VersionedReference);
        Same(page.Outcomes[2], IncludeOutcomes.Incomplete);
    }

    [Fact]
    public async Task ARequestThatCannotFitIsTooCostlyBeforeAnyCallIsSent()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Organization", "o1");
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient", "Organization");

        await Should.ThrowAsync<FetchBudgetExhaustedException>(() =>
            ResolveAsync(stage, shards, [Match("east", "p1", Org("Organization/o1"))], fits: _ => false));

        shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AShardFailureFailsThePageInsteadOfReturningNothing()
    {
        var shards = new ForwardIncludeShards { Failure = new HttpRequestException("down") };
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient", "Organization");

        ShardFailureException failure = await Should.ThrowAsync<ShardFailureException>(() =>
            ResolveAsync(stage, shards, [Match("east", "p1", Org("Organization/o1"))]));

        failure.Shard.ShouldBe(ShardId.Parse("east"));
    }

    [Fact]
    public async Task AnExhaustedCallAllowanceFailsBeforeAnyCallIsSent()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Organization", "o1");
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient", "Organization");

        await Should.ThrowAsync<FetchBudgetExhaustedException>(() =>
            ResolveAsync(stage, shards, [Match("east", "p1", Org("Organization/o1"))], allowance: 0));

        shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACanceledRequestPropagatesCancellation()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Organization", "o1");
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient", "Organization");
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            stage.ResolveAsync([Match("east", "p1", Org("Organization/o1"))], shards, SearchWorld.Registry, TestSpecifications.R4, _ => true, 10, 100, canceled.Token));

        shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task NoMatchesAndMatchesWithoutTheReferenceMakeNoCall()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Organization", "o1");
        ForwardIncludeStage stage = Stage("_include=Patient:organization", "Patient", "Organization");

        ForwardIncludePage none = await ResolveAsync(stage, shards, []);
        ForwardIncludePage bare = await ResolveAsync(stage, shards, [Match("east", "p1")]);

        none.Includes.ShouldBeEmpty();
        none.Outcomes.ShouldBeEmpty();
        bare.Includes.ShouldBeEmpty();
        bare.Outcomes.ShouldBeEmpty();
        shards.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ATargetThatIsAMatchOfThePageIsNeverRequested()
    {
        var shards = new ForwardIncludeShards();
        shards.Add("east", "Patient", "p2");
        ForwardIncludeStage stage = Stage("_include=Patient:link:Patient", "Patient");

        ForwardIncludePage page = await ResolveAsync(stage, shards, [Match("east", "p1", Link("Patient/p2")), Match("east", "p2")]);

        page.Includes.ShouldBeEmpty();
        page.Outcomes.ShouldBeEmpty();
        shards.Calls.ShouldBeEmpty();
    }

    private static Task<ForwardIncludePage> ResolveAsync(
        ForwardIncludeStage stage,
        ForwardIncludeShards shards,
        IReadOnlyList<ShardEntry> matches,
        int cap = 100,
        int allowance = 10,
        Func<ShardSearchRequest, bool>? fits = null) =>
        stage.ResolveAsync(matches, shards, SearchWorld.Registry, TestSpecifications.R4, fits ?? (_ => true), allowance, cap,
            TestContext.Current.CancellationToken);

    private static ForwardIncludeStage Stage(string query, params string[] readable) =>
        ForwardIncludeStage.Create(Plan(query), Access(readable)).ShouldNotBeNull();

    private static QueryPlan Plan(string query)
    {
        var options = new FederationOptions();
        var planner = new SearchPlanner(View, options.ChainResolution, options.Limits);
        return planner.Plan(Patient, SearchQuery.Parse("?" + query).Query.ShouldNotBeNull()).Plan.ShouldNotBeNull();
    }

    private static CallerAccess Access(params string[] readable)
    {
        var identity = new ClaimsIdentity([new Claim("roles", "Reader")], "TestAuthentication");
        var grants = new Dictionary<string, IReadOnlyCollection<ResourceType>>
        {
            ["Reader"] = [.. readable.Select(ResourceType.Parse)],
        };
        return CallerAccess.Evaluate(
            AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme)), Scheme, grants);
    }

    private static ShardEntry Match(string shard, string id, params string[] members) =>
        new(
            new ResourceKey(ShardId.Parse(shard), Patient, ResourceId.Parse(id)),
            "1",
            null,
            Encoding.UTF8.GetBytes($$"""{"resourceType":"Patient","id":"{{id}}"{{string.Concat(members.Select(m => "," + m))}}}"""));

    private static string Org(string reference) => $"\"managingOrganization\":{{\"reference\":\"{reference}\"}}";

    private static string Doctor(string reference) => $"\"generalPractitioner\":[{{\"reference\":\"{reference}\"}}]";

    private static string Link(string reference) => $"\"link\":[{{\"other\":{{\"reference\":\"{reference}\"}},\"type\":\"seealso\"}}]";

    private static string Text(ReadOnlyMemory<byte> outcome) => Encoding.UTF8.GetString(outcome.Span);

    private static void Same(ReadOnlyMemory<byte> actual, ReadOnlyMemory<byte> expected) =>
        actual.ToArray().ShouldBe(expected.ToArray());

    private static SearchCapabilities Capabilities()
    {
        ResourceType organization = ResourceType.Parse("Organization");
        ResourceType practitioner = ResourceType.Parse("Practitioner");
        List<SearchParameterSupport> patientParameters =
        [
            new("_id", SearchParamType.Token, null),
            new("organization", SearchParamType.Reference, null),
            new("general-practitioner", SearchParamType.Reference, null),
            new("link", SearchParamType.Reference, null),
        ];
        ResourceSearchSupport[] resources =
        [
            new(Patient, patientParameters, ["Patient:organization", "Patient:general-practitioner", "Patient:link"], []),
            new(organization, [new("_id", SearchParamType.Token, null)], [], []),
            new(practitioner, [new("_id", SearchParamType.Token, null)], [], []),
        ];
        ReferencePathCertification Path(ResourceType target, string code) => new(
            new ReferencePath(Patient, code, target), ReferencePathOperations.IncludeExtraction, ReferenceSearchForms.None, ReferenceSearchForms.None);
        var certification = new SearchCertification(
            new Dictionary<SearchParamType, IReadOnlyCollection<string>> { [SearchParamType.String] = ["exact"] },
            [SearchParamType.String, SearchParamType.Token],
            [SearchParamType.String, SearchParamType.Token, SearchParamType.Reference],
            ["Patient?"],
            [Path(organization, "organization"), Path(practitioner, "general-practitioner"), Path(Patient, "link")]);
        return new SearchCapabilities(
            SearchWorld.Registry,
            SearchWorld.Registry.Shards.Select(s => new ShardSearchCapability(s.Id, resources, certification, "4.0.1")),
            TestSpecifications.R4);
    }
}
