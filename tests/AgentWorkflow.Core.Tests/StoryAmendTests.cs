using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `direction-amended` and `plan-resubmitted` in both sample workflows: a small fix to approved technical direction keeps the test plan
// and skips a second design review.
public sealed class StoryAmendTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return d.FullName;
        throw new DirectoryNotFoundException("samples/features not found above the test binary");
    }

    public static TheoryData<string> Yamls => new() { "agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml" };

    private static readonly string[] Children = ["T-1", "CR-1", "SR-1"];

    private static (PlanningEngine Engine, InMemoryStateStore Store) World(string yaml, string state, string plan = "the plan", Activities? activities = null)
    {
        var loaded = ProductSamplesTests.Load(yaml);
        var def = loaded.Value ?? throw new InvalidOperationException($"{loaded.Violation?.Code}: {loaded.Violation?.Message}");
        var store = new InMemoryStateStore();
        var fields = D((HierarchyFields.Type, "story"), ("title", "T"), ("technical-direction", "old"), ("test-plan", plan));
        if (activities is not null) fields["activities"] = Facets.Set(activities).ShouldBeOfType<SetField>().Value;
        store.Seed(new ItemSnapshot("S-1", state, fields, 0));
        store.Seed(new ItemSnapshot("T-1", "backlog", D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "S-1")), 0));
        store.Seed(new ItemSnapshot("CR-1", "pending", D((HierarchyFields.Type, "code-review"), (HierarchyFields.Parent, "S-1")), 0));
        store.Seed(new ItemSnapshot("SR-1", "pending", D((HierarchyFields.Type, "security-review"), (HierarchyFields.Parent, "S-1")), 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(new FixedClock()));
        return (engine, store);
    }

    private static Task<Outcome<FireResult>> Fire(PlanningEngine engine, string trigger, string role, object? output = null, string actor = "a") =>
        engine.Fire(new Event("submit", "S-1", role, D(("trigger", trigger), ("actor", actor), ("output", output ?? (trigger == "release" ? new Dictionary<string, object?>() : null)))), Ct);

    private static Dictionary<string, object?> Direction => D(("technical-direction", "new"));

    private static async Task<string[]> ChildStates(InMemoryStateStore store) =>
        [.. await Task.WhenAll(Children.Select(async c => (await store.Get(c, Ct))!.State))];

    [Theory]
    [MemberData(nameof(Yamls))]
    public void Both_samples_declare_the_amend_for_architect_and_human_in_both_states(string yaml)
    {
        var def = ProductSamplesTests.Load(yaml).Value!;

        var amends = def.Actions.Where(a => a.Type == "story" && a.Name.EndsWith("direction-amended", StringComparison.Ordinal)).ToList();

        amends.Select(a => a.From).Order().ShouldBe(["architected", "test-planned"]);
        amends.ShouldAllBe(a => a.Roles.Order().SequenceEqual(new[] { "architect", "human" }));
        File.Exists(Path.Combine(Root(), "samples", "schemas", "story-plan-resubmit.json")).ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task An_amend_in_architected_replaces_the_direction_and_the_story_stays(string yaml)
    {
        var (engine, store) = World(yaml, "architected");

        var amended = await Fire(engine, "direction-amended", "architect", Direction);

        amended.IsOk.ShouldBeTrue($"{amended.Violation?.Code}: {amended.Violation?.Message}");
        var after = (await store.Get("S-1", Ct))!;
        (after.State, after.Fields["technical-direction"], after.Fields["test-plan"]).ShouldBe(("architected", "new", "the plan"));
        (await ChildStates(store)).ShouldBe(["backlog", "pending", "pending"]);
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task An_amend_in_test_planned_lands_in_architected_not_defined(string yaml)
    {
        var (engine, store) = World(yaml, "test-planned");

        var amended = await Fire(engine, "direction-amended", "human", Direction);

        amended.IsOk.ShouldBeTrue($"{amended.Violation?.Code}: {amended.Violation?.Message}");
        var after = (await store.Get("S-1", Ct))!;
        (after.State, after.Fields["technical-direction"], after.Fields["test-plan"]).ShouldBe(("architected", "new", "the plan"));
        (await ChildStates(store)).ShouldBe(["backlog", "pending", "pending"]);
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task Other_roles_are_denied_the_amend(string yaml)
    {
        foreach (var state in new[] { "architected", "test-planned" })
        {
            foreach (var role in new[] { "business-analyst", "qa", "spec-reviewer", "dev" })
            {
                var (engine, store) = World(yaml, state);
                var before = (await store.Get("S-1", Ct))!;

                var refused = await Fire(engine, "direction-amended", role, Direction);

                refused.Violation!.Code.ShouldBe("role-denied");
                var after = (await store.Get("S-1", Ct))!;
                (after.Token, after.Fields["technical-direction"]).ShouldBe((before.Token, "old"));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task The_amend_does_not_exist_in_other_states(string yaml)
    {
        foreach (var state in new[] { "defined", "design-review", "plan-review", "in-progress" })
        {
            var (engine, store) = World(yaml, state);
            var before = (await store.Get("S-1", Ct))!;

            var refused = await Fire(engine, "direction-amended", "architect", Direction);

            refused.Violation!.Code.ShouldBe("no-action");
            (await store.Get("S-1", Ct))!.Token.ShouldBe(before.Token);
        }
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task A_live_qa_lease_refuses_the_amend_until_qa_releases(string yaml)
    {
        var (engine, store) = World(yaml, "architected");
        (await Fire(engine, "claim", "qa", actor: "qa-1")).IsOk.ShouldBeTrue();
        var before = (await store.Get("S-1", Ct))!;

        var refused = await Fire(engine, "direction-amended", "architect", Direction, "arch-1");

        refused.Violation!.Code.ShouldBe("lease-held");
        var held = (await store.Get("S-1", Ct))!;
        (held.Token, held.Fields["technical-direction"]).ShouldBe((before.Token, "old"));

        (await Fire(engine, "release", "qa", actor: "qa-1")).IsOk.ShouldBeTrue();
        var amended = await Fire(engine, "direction-amended", "architect", Direction, "arch-1");
        amended.IsOk.ShouldBeTrue($"{amended.Violation?.Code}: {amended.Violation?.Message}");
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task After_an_amend_qa_revises_the_plan_and_resubmits_it_to_plan_review(string yaml)
    {
        var (engine, store) = World(yaml, "test-planned");
        (await Fire(engine, "direction-amended", "architect", Direction)).IsOk.ShouldBeTrue();

        var revised = await Fire(engine, "test-plan-revised", "qa", D(("test-plan", "revised plan")));
        (await Fire(engine, "claim", "qa")).IsOk.ShouldBeTrue();
        var drafted = await Fire(engine, "drafted", "qa", D(("test-plan", "revised plan")));

        revised.IsOk.ShouldBeTrue($"{revised.Violation?.Code}: {revised.Violation?.Message}");
        drafted.IsOk.ShouldBeTrue($"{drafted.Violation?.Code}: {drafted.Violation?.Message}");
        var after = (await store.Get("S-1", Ct))!;
        (after.State, after.Fields["test-plan"], after.Fields["technical-direction"]).ShouldBe(("plan-review", "revised plan", "new"));
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task Plan_resubmitted_sends_the_kept_plan_to_plan_review_unchanged(string yaml)
    {
        var (engine, store) = World(yaml, "test-planned");
        (await Fire(engine, "direction-amended", "architect", Direction)).IsOk.ShouldBeTrue();

        (await Fire(engine, "claim", "qa")).IsOk.ShouldBeTrue();
        var resubmitted = await Fire(engine, "plan-resubmitted", "qa", D());

        resubmitted.IsOk.ShouldBeTrue($"{resubmitted.Violation?.Code}: {resubmitted.Violation?.Message}");
        var after = (await store.Get("S-1", Ct))!;
        (after.State, after.Fields["test-plan"]).ShouldBe(("plan-review", "the plan"));
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task Plan_resubmitted_is_refused_without_a_plan_and_nothing_is_written(string yaml)
    {
        var (engine, store) = World(yaml, "architected", plan: "  ");
        (await Fire(engine, "claim", "qa")).IsOk.ShouldBeTrue();
        var before = (await store.Get("S-1", Ct))!;

        var refused = await Fire(engine, "plan-resubmitted", "qa", D());

        refused.Violation!.Code.ShouldBe("part-invalid");
        var after = (await store.Get("S-1", Ct))!;
        (after.State, after.Token).ShouldBe(("architected", before.Token));
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task Plan_resubmitted_takes_no_output_properties(string yaml)
    {
        var (engine, store) = World(yaml, "architected");
        (await Fire(engine, "claim", "qa")).IsOk.ShouldBeTrue();
        var before = (await store.Get("S-1", Ct))!;

        var refused = await Fire(engine, "plan-resubmitted", "qa", D(("test-plan", "x")));

        refused.IsOk.ShouldBeFalse();
        var after = (await store.Get("S-1", Ct))!;
        (after.State, after.Token).ShouldBe(("architected", before.Token));
    }

    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task Plan_resubmitted_is_qa_only_and_architected_only(string yaml)
    {
        var (engine, _) = World(yaml, "architected");
        var (engine2, _) = World(yaml, "defined");

        var wrongRole = await Fire(engine, "plan-resubmitted", "architect", D());
        var wrongState = await Fire(engine2, "plan-resubmitted", "qa", D());

        wrongRole.Violation!.Code.ShouldBe("no-action");
        wrongState.Violation!.Code.ShouldBe("no-action");
    }

    // Binding plan case P5: plan-resubmitted closes a plan-review send-back the way drafted does.
    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task Plan_resubmitted_resolves_the_plan_review_send_back_like_drafted_does(string yaml)
    {
        var sentBack = new ActivityRecord("review-pass", "findings", "plan gaps", "spec-reviewer", new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.Zero), null, null,
            [new ActivityFinding("gap", "case missing")]);
        var (engine, store) = World(yaml, "architected", activities: new Activities([sentBack]));
        (await Fire(engine, "claim", "qa")).IsOk.ShouldBeTrue();
        (await store.Get("S-1", Ct))!.Read<Activities>().Value!.Items.ShouldAllBe(a => !a.IsResolved);

        var resubmitted = await Fire(engine, "plan-resubmitted", "qa", D());

        resubmitted.IsOk.ShouldBeTrue($"{resubmitted.Violation?.Code}: {resubmitted.Violation?.Message}");
        var after = (await store.Get("S-1", Ct))!;
        after.State.ShouldBe("plan-review");
        var records = after.Read<Activities>().Value!.Items;
        records.Single().IsResolved.ShouldBeTrue();
        records.Single().Findings!.Single().Title.ShouldBe("gap");
    }

    // AC9: the reviewer's plan-review context carries the amended direction and the revised plan. Q1: QA's architected context carries the kept plan.
    [Theory]
    [MemberData(nameof(Yamls))]
    public async Task Plan_review_context_shows_direction_and_plan_and_architected_context_shows_the_kept_plan(string yaml)
    {
        var reads = ProductSamplesTests.Load(yaml).Value!.Reads!;
        var (engine, store) = World(yaml, "test-planned");
        (await Fire(engine, "direction-amended", "architect", Direction)).IsOk.ShouldBeTrue();
        (await Fire(engine, "test-plan-revised", "qa", D(("test-plan", "revised plan")))).IsOk.ShouldBeTrue();
        (await Fire(engine, "claim", "qa")).IsOk.ShouldBeTrue();
        (await Fire(engine, "plan-resubmitted", "qa", D())).IsOk.ShouldBeTrue();

        var planReview = reads.Stages["story"]["plan-review"].For("spec-reviewer").Parts;
        var architected = reads.Stages["story"]["architected"].For("qa").Parts;

        planReview.ShouldContain("technical-direction");
        planReview.ShouldContain("test-plan");
        architected.ShouldContain("test-plan");
        var story = (await store.Get("S-1", Ct))!;
        (story.State, story.Fields["technical-direction"], story.Fields["test-plan"]).ShouldBe(("plan-review", "new", "revised plan"));
    }

    [Fact]
    public void No_src_file_names_the_amend_vocabulary()
    {
        var root = Root();
        var hits = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => new[] { "direction-amended", "plan-resubmitted" }.Any(w => File.ReadAllText(f).Contains(w, StringComparison.Ordinal)))
            .ToList();

        hits.ShouldBeEmpty();
    }
}
