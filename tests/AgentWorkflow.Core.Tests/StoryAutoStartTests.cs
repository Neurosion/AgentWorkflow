using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The first dev claim of a task under a test-planned story starts the story in the same plan, on the shipped samples; a story whose
// depends-on is unmet holds every lease-taking child.
public sealed class StoryAutoStartTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] SampleFiles = ["agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml"];

    private const string WidenedGuard = "if: {parent-in: [test-planned, in-progress]}, effects: [{target: parent, types: [story], states: test-planned, fire: started}], before:";

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class TickClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    // The sample catalog with its worktree commands replaced: records each call (command, item) and can fail or run a hook.
    private sealed class Worktrees(IExpandsPlaceholders catalog) : IExpandsPlaceholders
    {
        private static readonly string[] Names = ["open-worktree", "prepare-task-worktree", "prune-worktrees", "attach-worktree"];

        public bool Expands(string command) => catalog.Expands(command);

        public List<(string Command, string Item)> Calls { get; } = [];
        public bool Fail { get; set; }
        public Func<string, Task>? Hook { get; set; }

        public IEnumerable<CommandSpec> Specs() => catalog.Specs().Where(c => !Names.Contains(c.Name)).Concat(Names.Select(Spec));

        private CommandSpec Spec(string name) => new(name, Effect.Reads, null, async (c, _) =>
        {
            Calls.Add((name, c.Item.Id));
            if (Opens(name) && Hook is { } hook) await hook(c.Item.Id);
            return Fail ? Outcome<CommandResult>.Fail("command-failed", "git refused") : new Outcome<CommandResult>.Ok(new CommandResult(null));
        }, SideEffects: true);

        public int Opened(string item) => Calls.Count(c => Opens(c.Command) && c.Item == item);

        private static bool Opens(string command) => command is "open-worktree" or "prepare-task-worktree";
    }

    private static string SamplesDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return Path.Combine(d.FullName, "samples");
        throw new DirectoryNotFoundException("samples not found above the test binary");
    }

    private sealed record Rig(Dispatcher Claims, InMemoryStateStore Store, Worktrees Worktrees, TickClock Clock)
    {
        public Task<Outcome<ClaimOutcome>> Claim(string actor, string? item = null, string role = "dev", string state = "backlog") =>
            Claims.ClaimNext(new ClaimRequest(role, actor, state, "submit", item, D(("trigger", "claim"))), Ct);

        public async Task<ItemSnapshot> Item(string id) => (await Store.Get(id, Ct))!;

        public async Task<IReadOnlyList<LogEntry>> History(string id) => (await Item(id)).Read<TransitionLog>().Value!.Entries;

        public async Task<IReadOnlyList<LogEntry>> Starts(string id) => (await History(id)).Where(e => e.From == "test-planned" && e.To == "in-progress").ToList();
    }

    private static Rig Build(Action<InMemoryStateStore> seed, Func<string, string>? edit = null, string workflow = "agentworkflow.workflow.yaml")
    {
        var clock = new TickClock();
        var samples = SamplesDir();
        // Only the worktree commands are faked; every other sample command runs against a throwaway repo.
        var worktrees = new Worktrees(SampleRepo.Catalog());
        var loaded = new ProductYamlLoader(
            [worktrees, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
             new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
             new HierarchyCommands(), new GateCommands()],
            schemaRoot: samples).LoadCombined((edit ?? (t => t))(File.ReadAllText(Path.Combine(samples, workflow))));
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var def = loaded.Value!;
        var store = new InMemoryStateStore();
        seed(store);
        var engine = EngineRig.Create(store, def.Registry, def.Actions, def.ToEngineOptions(clock));
        return new Rig(new Dispatcher(engine, store), store, worktrees, clock);
    }

    private static ItemSnapshot Story(string id, string state, params string[] dependsOn) =>
        new(id, state, dependsOn.Length == 0
            ? D((HierarchyFields.Type, "story"))
            : D((HierarchyFields.Type, "story"), ("links", D(("depends-on", dependsOn.Cast<object?>().ToList())))), 0);

    private static ItemSnapshot Task(string id, string parent, string state = "backlog") =>
        new(id, state, D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, parent), ("scope", new List<object?> { "src/**" })), 0);

    private static ItemSnapshot Dep(string id, string state, string type = "story") => new(id, state, D((HierarchyFields.Type, type)), 0);

    private static Rig TestPlanned(params string[] depStates) => Build(s =>
    {
        s.Seed(Story("S-1", "test-planned", depStates.Select((_, i) => "D-" + i).ToArray()));
        for (var i = 0; i < depStates.Length; i++) s.Seed(Dep("D-" + i, depStates[i]));
        s.Seed(Task("T-1", "S-1"));
        s.Seed(Task("T-2", "S-1"));
    });

    private static void Ok(Outcome<ClaimOutcome> r) => r.IsOk.ShouldBeTrue($"{r.Violation?.Code}: {r.Violation?.Message}");

    // TC10
    [Fact]
    public async Task A_task_of_a_test_planned_story_with_met_dependencies_is_offered_to_dev()
    {
        var rig = TestPlanned("done");

        var r = await rig.Claim("dev-a");

        Ok(r);
        r.Value!.Item.Id.ShouldBe("T-1");
    }

    // TC11
    [Fact]
    public async Task One_claim_leases_the_task_and_starts_the_story_under_the_claiming_actor()
    {
        var rig = TestPlanned("done");

        Ok(await rig.Claim("dev-a", "T-1"));

        (await rig.Item("T-1")).Fields[LeaseFields.ClaimedBy].ShouldBe("dev-a");
        (await rig.Item("S-1")).State.ShouldBe("in-progress");
        var starts = await rig.Starts("S-1");
        var start = starts.ShouldHaveSingleItem();
        (start.Actor, start.ActorName, start.Action).ShouldBe(("system", "dev-a", "story:test-planned/started@effect"));
    }

    // TC12
    [Fact]
    public async Task A_story_with_an_unmet_dependency_is_held_and_nothing_is_opened_or_written()
    {
        var rig = TestPlanned("in-progress");
        var storyBefore = await rig.Item("S-1");

        var r = await rig.Claim("dev-a");

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("no-ready-task");
        r.Violation.Message.ShouldContain("link-unsatisfied");
        r.Violation.Message.ShouldContain("link \"depends-on\" of ancestor S-1 to D-0 is not satisfied");
        (await rig.Item("S-1")).ShouldBe(storyBefore);
        rig.Worktrees.Calls.ShouldBeEmpty();
        (await rig.Item("T-1")).Fields.ShouldNotContainKey(LeaseFields.ClaimedBy);
    }

    // TC13
    [Fact]
    public async Task A_dependency_that_completes_releases_the_story_to_the_next_scan()
    {
        var rig = TestPlanned("in-progress");
        (await rig.Claim("dev-a")).IsOk.ShouldBeFalse();

        rig.Store.Seed(Dep("D-0", "done"));
        Ok(await rig.Claim("dev-a"));

        (await rig.Item("S-1")).State.ShouldBe("in-progress");
        (await rig.Starts("S-1")).ShouldHaveSingleItem().ActorName.ShouldBe("dev-a");
    }

    // TC14
    [Fact]
    public async Task An_unmet_story_dependency_holds_every_lease_taking_child_of_a_started_story()
    {
        var rig = Build(s =>
        {
            s.Seed(Story("S-1", "in-progress", "D-0"));
            s.Seed(Dep("D-0", "in-progress"));
            s.Seed(Task("T-1", "S-1"));
            s.Seed(Task("T-2", "S-1", "in-review"));
            s.Seed(new ItemSnapshot("F-1", "open", D((HierarchyFields.Type, "finding"), (HierarchyFields.Parent, "S-1")), 0));
            s.Seed(Story("S-2", "in-progress"));
            s.Seed(Task("T-3", "S-2"));
        });

        var refusals = new[]
        {
            await rig.Claim("dev-a", "T-1"),
            await rig.Claim("rev-a", "T-2", "code-reviewer", "in-review"),
            await rig.Claim("dev-a", "F-1", "dev", "open"),
        };

        foreach (var r in refusals)
        {
            r.IsOk.ShouldBeFalse();
            r.Violation!.Message.ShouldContain("link \"depends-on\" of ancestor S-1 to D-0 is not satisfied");
        }
        Ok(await rig.Claim("dev-a", "T-3"));
    }

    // TC15
    [Fact]
    public async Task Each_target_type_satisfies_a_dependency_only_in_its_satisfies_dependencies_states()
    {
        var satisfying = SatisfyingStates(File.ReadAllText(Path.Combine(SamplesDir(), "agentworkflow.workflow.yaml")));
        satisfying.ShouldNotBeEmpty();

        foreach (var (type, state, expected) in satisfying)
        {
            var each = Build(s =>
            {
                s.Seed(Story("S-1", "test-planned", "D-0"));
                s.Seed(Dep("D-0", state, type));
                s.Seed(Task("T-1", "S-1"));
            });

            var r = await each.Claim("dev-a", "T-1");

            r.IsOk.ShouldBe(expected, $"{type} in {state}");
        }
    }

    // (type, state, satisfies) for each state of the types that satisfy dependencies, plus one state per type that does not.
    private static List<(string Type, string State, bool Satisfies)> SatisfyingStates(string yaml)
    {
        var result = new List<(string, string, bool)>();
        string? type = null;
        foreach (var line in yaml.Split('\n'))
        {
            var head = System.Text.RegularExpressions.Regex.Match(line, @"^  ([a-z-]+):\s*(#.*)?\r?$");
            if (head.Success) type = Array.IndexOf(["story", "task", "finding", "code-review", "security-review", "decision"], head.Groups[1].Value) >= 0 ? head.Groups[1].Value : null;
            else if (line.Length > 0 && line[0] != ' ' && line[0] != '#') type = null;
            var state = System.Text.RegularExpressions.Regex.Match(line, @"^      ([a-z-]+): \{(.*)\}\s*$");
            if (type is not null && state.Success && state.Groups[2].Value.Contains("satisfies-dependencies: true"))
                result.Add((type, state.Groups[1].Value, true));
        }
        result.Add(("story", "in-progress", false));
        result.Add(("task", "backlog", false));
        return result;
    }

    // TC16
    [Fact]
    public async Task A_workflow_without_the_auto_start_keys_keeps_the_hand_start()
    {
        var rig = Build(s =>
        {
            s.Seed(Story("S-1", "test-planned"));
            s.Seed(Task("T-1", "S-1"));
        }, t => t.Replace(WidenedGuard, "if: {parent-in: in-progress}, before:"));

        var offered = await rig.Claim("dev-a");

        offered.IsOk.ShouldBeFalse();
        offered.Violation!.Message.ShouldContain("parent-state");
        (await rig.Item("S-1")).State.ShouldBe("test-planned");
        var started = await rig.Claims.ClaimNext(new ClaimRequest("dev", "dev-a", "test-planned", "submit", "S-1", D(("trigger", "started"))), Ct);
        Ok(started);
        Ok(await rig.Claim("dev-a"));
        var start = (await rig.Starts("S-1")).ShouldHaveSingleItem();
        (start.Actor, start.ActorName).ShouldBe(("dev", "dev-a"));
    }

    // TC17
    [Fact]
    public async Task A_second_claim_under_a_started_story_does_not_start_it_again()
    {
        var rig = TestPlanned("done");
        Ok(await rig.Claim("dev-a", "T-1"));
        var before = await rig.History("S-1");

        Ok(await rig.Claim("dev-b", "T-2"));

        (await rig.Item("S-1")).State.ShouldBe("in-progress");
        (await rig.History("S-1")).ShouldBe(before);
    }

    // TC18
    [Fact]
    public async Task Two_claims_that_race_on_the_story_start_it_once_and_both_win()
    {
        var rig = TestPlanned("done");
        var raced = false;
        rig.Worktrees.Hook = async item =>
        {
            if (raced || item != "T-2") return;
            raced = true;
            Ok(await rig.Claim("dev-a", "T-1"));
        };

        Ok(await rig.Claim("dev-b", "T-2"));

        (await rig.Item("T-1")).Fields[LeaseFields.ClaimedBy].ShouldBe("dev-a");
        (await rig.Item("T-2")).Fields[LeaseFields.ClaimedBy].ShouldBe("dev-b");
        (await rig.Item("S-1")).State.ShouldBe("in-progress");
        (await rig.Starts("S-1")).ShouldHaveSingleItem().ActorName.ShouldBe("dev-a");
        rig.Worktrees.Opened("T-2").ShouldBe(2);
    }

    // TC19
    [Fact]
    public async Task A_claim_that_loses_every_round_is_refused_with_nothing_written()
    {
        var rig = TestPlanned("done");
        var token = 0L;
        rig.Worktrees.Hook = async _ =>
        {
            var story = await rig.Item("S-1");
            rig.Store.Seed(story with { Token = story.Token + 1 });
            token++;
        };
        var storyBefore = await rig.Item("S-1");

        var r = await rig.Claim("dev-a", "T-1");

        r.IsOk.ShouldBeFalse();
        token.ShouldBe(3);
        (await rig.Item("T-1")).Fields.ShouldNotContainKey(LeaseFields.ClaimedBy);
        (await rig.Item("S-1")).State.ShouldBe("test-planned");
        (await rig.Item("S-1")).ShouldBe(storyBefore with { Token = storyBefore.Token + 3 });
    }

    // TC20
    [Fact]
    public async Task A_hand_start_records_the_dev_and_a_later_claim_adds_no_start()
    {
        var rig = TestPlanned("done");

        var started = await rig.Claims.ClaimNext(new ClaimRequest("dev", "dev-a", "test-planned", "submit", "S-1", D(("trigger", "started"))), Ct);
        Ok(started);
        Ok(await rig.Claim("dev-a", "T-1"));

        var start = (await rig.Starts("S-1")).ShouldHaveSingleItem();
        (start.Actor, start.ActorName, start.Action).ShouldBe(("dev", "dev-a", "story:test-planned/started"));
    }

    // TC21
    [Fact]
    public async Task A_hand_start_ignores_depends_on_while_the_children_stay_held()
    {
        var rig = TestPlanned("in-progress");

        Ok(await rig.Claims.ClaimNext(new ClaimRequest("dev", "dev-a", "test-planned", "submit", "S-1", D(("trigger", "started"))), Ct));

        (await rig.Item("S-1")).State.ShouldBe("in-progress");
        (await rig.Claim("dev-a", "T-1")).Violation!.Message.ShouldContain("link-unsatisfied");
    }

    // TC22
    [Fact]
    public async Task A_claim_by_id_under_an_unmet_dependency_is_refused_before_any_command_runs()
    {
        var rig = TestPlanned("in-progress");

        var r = await rig.Claim("dev-a", "T-1");

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("link \"depends-on\" of ancestor S-1 to D-0 is not satisfied");
        (await rig.Item("S-1")).State.ShouldBe("test-planned");
        (await rig.Starts("S-1")).ShouldBeEmpty();
        rig.Worktrees.Calls.ShouldBeEmpty();
    }

    // TC23
    [Fact]
    public async Task A_claim_whose_worktree_cannot_open_leaves_the_task_unleased_and_the_story_unstarted()
    {
        var rig = TestPlanned("done");
        rig.Worktrees.Fail = true;
        var storyBefore = await rig.Item("S-1");
        var taskBefore = await rig.Item("T-1");

        var r = await rig.Claim("dev-a", "T-1");

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("before-failed");
        (await rig.Item("S-1")).ShouldBe(storyBefore);
        (await rig.Item("T-1")).ShouldBe(taskBefore);
    }

    // TC24 (extra)
    [Fact]
    public async Task A_claim_under_a_story_in_another_state_or_held_by_another_dev_does_not_start_anything()
    {
        var rig = Build(s =>
        {
            s.Seed(Story("S-1", "test-planned"));
            s.Seed(Story("S-2", "in-review"));
            s.Seed(Task("T-1", "S-1"));
            s.Seed(Task("T-2", "S-2"));
        });
        Ok(await rig.Claim("dev-a", "T-1"));

        var held = await rig.Claim("dev-b", "T-1");
        var wrongStory = await rig.Claim("dev-b", "T-2");

        held.IsOk.ShouldBeFalse();
        wrongStory.IsOk.ShouldBeFalse();
        (await rig.Item("S-2")).State.ShouldBe("in-review");
        (await rig.Starts("S-1")).ShouldHaveSingleItem().ActorName.ShouldBe("dev-a");
        (await rig.History("S-2")).ShouldBeEmpty();
    }

    // TC25
    [Theory]
    [InlineData("agentworkflow.workflow.yaml")]
    [InlineData("agentworkflow.dogfood.workflow.yaml")]
    public void The_samples_declare_the_auto_start_keys(string workflow)
    {
        var text = File.ReadAllText(Path.Combine(SamplesDir(), workflow));

        text.ShouldContain(WidenedGuard);
        text.ShouldContain("started: {roles: [dev, system], to: in-progress}");
        text.ShouldContain("inputs: {link: depends-on, ancestors: true}");
    }
}
