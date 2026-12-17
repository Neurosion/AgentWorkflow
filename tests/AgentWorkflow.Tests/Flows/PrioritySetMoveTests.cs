using AgentWorkflow.Core.Tests;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// The `priority-set` move of both sample workflows, run through the real engine on a file store.
public sealed class PrioritySetMoveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-priority-set").FullName;
    private FileStateStore _store = null!;
    private EngineWorld _world = null!;

    public static TheoryData<string> Workflows => ["agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml"];

    public static TheoryData<string, string> WorkflowByType => new()
    {
        { "agentworkflow.workflow.yaml", "story" }, { "agentworkflow.workflow.yaml", "spike" },
        { "agentworkflow.dogfood.workflow.yaml", "story" }, { "agentworkflow.dogfood.workflow.yaml", "spike" },
    };

    public static TheoryData<string, string, string> WorkflowByTypeAndRole()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var wf in new[] { "agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml" })
            foreach (var type in new[] { "story", "spike" })
                foreach (var role in new[] { "architect", "human" })
                    data.Add(wf, type, role);
        return data;
    }

    private static readonly Dictionary<string, string[]> OpenStates = new()
    {
        ["story"] = ["backlog", "definition-review", "defined", "design-review", "architected", "plan-review", "test-planned", "in-progress", "in-review", "merging", "awaiting-decision"],
        ["spike"] = ["backlog", "in-review", "awaiting-decision"],
    };

    private static readonly string[] Terminal = ["done", "obsolete", "cancelled"];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void Build(string workflow)
    {
        var catalog = SampleRepo.Catalog();
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(Samples, workflow), catalog: catalog);
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    private async Task Seed(string id, string type, string state = "backlog", object? priority = null, string? holder = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type, ["title"] = id, ["description"] = "d" };
        if (priority is not null) fields["priority"] = priority;
        if (holder is not null)
        {
            fields[LeaseFields.ClaimedBy] = holder;
            fields[LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(1).ToString("O");
        }

        (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private Task<Outcome<FireResult>> Set(string id, string role, object? priority, string actor = "actor-1") =>
        _world.Service.Submit(id, role, actor, "priority-set", new Dictionary<string, object?> { ["priority"] = priority }, Ct);

    private sealed class FixedActor(string role) : IActorContext
    {
        public Actor Actor => new(new ActorId("actor-1"), new RoleName(role));
    }

    // The tool path: output is schema-checked first, so a bad value reads `schema-invalid` (condition `output-valid`).
    private Task<Outcome<AgentWorkflow.Application.Views.SubmitView>> Tool(string id, string role, string json) =>
        new EngineSubmitFlow(_world.Service, _world.Claims, new FixedActor(role), _world.Reader)
            .RunAsync(id, JsonDocument.Parse(json).RootElement, "priority-set", false, Ct);

    private async Task<ItemSnapshot> Stored(string id) => (await _store.Get(id, Ct))!;

    private async Task<object?> Own(string id) => (await Stored(id)).Fields.GetValueOrDefault("priority");

    private string Bytes(string id) => string.Concat(Directory.EnumerateFiles(Path.Combine(_dir, "items"), id + ".*").Select(File.ReadAllText));

    private async Task<int?> Shown(string id, string role = "architect") => (await _world.Reader.GetItem(id, false, null, null, role, "actor-1", Ct)).Value!.Priority;

    // TC-Y1
    [Theory]
    [MemberData(nameof(Workflows))]
    public void TC_Y1_both_samples_load_with_the_nullable_integer_schema(string workflow)
    {
        Build(workflow);

        var schema = File.ReadAllText(Path.Combine(Samples, "schemas", "priority-set.json"));
        using var doc = System.Text.Json.JsonDocument.Parse(schema);
        var root = doc.RootElement;

        root.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
        root.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldBe(["priority"]);
        var priority = root.GetProperty("properties").GetProperty("priority");
        priority.GetProperty("type").EnumerateArray().Select(e => e.GetString()).ShouldBe(["integer", "null"]);
        priority.GetProperty("minimum").GetInt32().ShouldBe(0);
        File.ReadAllText(Path.Combine(Samples, workflow)).ShouldContain("effects: [{target: self, set: {priority: {var: output.priority}}}]");
    }

    // TC-Y3: listed for architect and human on every open story and spike state, never on a terminal one or another type
    [Theory]
    [MemberData(nameof(WorkflowByType))]
    public async Task TC_Y3_the_move_is_a_side_move_on_every_open_state_for_architect_and_human_only(string workflow, string type)
    {
        Build(workflow);
        foreach (var state in OpenStates[type])
        {
            await Seed($"{type}-{state}", type, state);
            foreach (var role in new[] { "architect", "human" })
            {
                var explained = (await _world.Service.Explain($"{type}-{state}", role, "actor-1", Ct)).Value!;
                explained.ShouldContain(m => m.Move.Action.EndsWith("/priority-set", StringComparison.Ordinal), $"{type} {state} {role}: {string.Join(",", explained.Select(m => m.Move.Action + "/" + m.Move.Event))}");
            }

            foreach (var role in new[] { "business-analyst", "qa", "dev", "spec-reviewer", "code-reviewer", "security-reviewer" })
            {
                var explained = (await _world.Service.Explain($"{type}-{state}", role, "actor-1", Ct)).Value!;
                explained.ShouldNotContain(m => m.Move.Action.EndsWith("/priority-set", StringComparison.Ordinal), $"{type} {state} {role}");
            }
        }

        foreach (var state in Terminal)
        {
            await Seed($"{type}-{state}", type, state);
            var explained = (await _world.Service.Explain($"{type}-{state}", "architect", "actor-1", Ct)).Value!;
            explained.ShouldNotContain(m => m.Move.Action.EndsWith("/priority-set", StringComparison.Ordinal), $"{type} {state}");
        }
    }

    // TC-Y4
    [Fact]
    public void TC_Y4_no_src_file_names_the_move()
    {
        var src = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "src");

        var named = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && File.ReadAllText(f).Contains("priority-set", StringComparison.Ordinal));

        named.ShouldBeEmpty();
    }

    // TC-P1, TC-H1 part: value, state and lease
    [Theory]
    [MemberData(nameof(WorkflowByTypeAndRole))]
    public async Task TC_P1_sets_priority_without_changing_state_or_lease(string workflow, string type, string role)
    {
        Build(workflow);
        await Seed("A", type);

        var r = await Set("A", role, 3);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        var item = await Stored("A");
        item.State.ShouldBe("backlog");
        item.Fields.ContainsKey(LeaseFields.ClaimedBy).ShouldBeFalse();
        Convert.ToDouble(item.Fields["priority"]).ShouldBe(3);
        (await Shown("A", role)).ShouldBe(3);
    }

    // TC-P2, TC-P3
    [Theory]
    [MemberData(nameof(Workflows))]
    public async Task TC_P2_P3_zero_is_accepted_and_a_second_set_overwrites(string workflow)
    {
        Build(workflow);
        await Seed("A", "story");

        (await Set("A", "architect", 0)).IsOk.ShouldBeTrue();
        Convert.ToDouble(await Own("A")).ShouldBe(0);
        (await Set("A", "architect", 3)).IsOk.ShouldBeTrue();
        (await Set("A", "human", 5)).IsOk.ShouldBeTrue();

        (await Shown("A")).ShouldBe(5);
    }

    // TC-P4: every open state, driven from the type tables above
    [Theory]
    [MemberData(nameof(WorkflowByType))]
    public async Task TC_P4_accepted_in_every_open_state_and_the_state_stays(string workflow, string type)
    {
        Build(workflow);
        foreach (var state in OpenStates[type])
        {
            var id = $"{type}-{state}";
            await Seed(id, type, state);

            var r = await Set(id, "architect", 1);

            r.IsOk.ShouldBeTrue($"{id}: {r.Violation?.Code}: {r.Violation?.Message}");
            (await Stored(id)).State.ShouldBe(state);
        }
    }

    // TC-Y2 and TC-H2 part: null clears
    [Theory]
    [MemberData(nameof(Workflows))]
    public async Task TC_Y2_null_clears_the_priority_and_the_item_sorts_with_the_unranked(string workflow)
    {
        Build(workflow);
        await Seed("A", "story", priority: 3);
        await Seed("B", "story", priority: 1);
        await Seed("C", "story");

        var r = await Set("A", "architect", null);

        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        (await Own("A")).ShouldBeNull();
        (await Shown("A")).ShouldBeNull();
        var order = new List<string>();
        foreach (var actor in new[] { "ba-1", "ba-2", "ba-3" })
            order.Add((await _world.Service.ClaimNext("business-analyst", actor, null, Ct)).Value!.Item.Id);
        order.ShouldBe(["B", "A", "C"]);
    }

    // TC-V1, TC-V2
    [Theory]
    [InlineData("agentworkflow.workflow.yaml")]
    [InlineData("agentworkflow.dogfood.workflow.yaml")]
    public async Task TC_V1_V2_invalid_values_are_refused_and_nothing_is_written(string workflow)
    {
        Build(workflow);
        await Seed("A", "story");
        var before = Bytes("A");
        string[] bad = ["\"high\"", "1.5", "-1", "\"3\"", "true", "{}", "[]"];

        foreach (var value in bad)
        {
            var r = await Tool("A", "architect", $$"""{"priority": {{value}}}""");

            r.IsOk.ShouldBeFalse(value);
            r.Violation!.Code.ShouldBe("schema-invalid", $"{value}: {r.Violation.Message}");
            r.Violation.Message.ShouldContain("output-valid");
            r.Violation.Message.ShouldContain("$.priority");
            Bytes("A").ShouldBe(before);
        }

        foreach (var json in new[] { "{}", """{"priority": 1, "x": 1}""" })
        {
            var r = await Tool("A", "architect", json);

            r.Violation!.Code.ShouldBe("schema-invalid", json);
            r.Violation.Message.ShouldContain("output-valid");
            Bytes("A").ShouldBe(before);
        }
    }

    // TC-V3
    [Fact]
    public async Task TC_V3_huge_integers_are_accepted_and_order_after_a_small_one()
    {
        Build("agentworkflow.workflow.yaml");
        await Seed("A", "story");
        await Seed("B", "story", priority: 1);
        await Seed("C", "story");

        foreach (var (id, value) in new[] { ("A", 2147483648L), ("C", 9007199254740993L) })
        {
            var r = await Set(id, "architect", value);
            r.IsOk.ShouldBeTrue($"{value}: {r.Violation?.Code}: {r.Violation?.Message}");
        }

        var order = new List<string>();
        foreach (var actor in new[] { "ba-1", "ba-2", "ba-3" })
            order.Add((await _world.Service.ClaimNext("business-analyst", actor, null, Ct)).Value!.Item.Id);
        order.ShouldBe(["B", "A", "C"]);
    }

    // TC-R1
    [Theory]
    [InlineData("business-analyst")]
    [InlineData("qa")]
    [InlineData("dev")]
    [InlineData("spec-reviewer")]
    [InlineData("code-reviewer")]
    [InlineData("security-reviewer")]
    public async Task TC_R1_other_roles_are_denied_and_nothing_is_written(string role)
    {
        Build("agentworkflow.workflow.yaml");
        await Seed("A", "story");
        var before = Bytes("A");

        var r = await Set("A", role, 1);

        r.Violation!.Code.ShouldBe("role-denied");
        Bytes("A").ShouldBe(before);
    }

    // TC-T1
    [Theory]
    [MemberData(nameof(WorkflowByType))]
    public async Task TC_T1_terminal_states_have_no_such_action(string workflow, string type)
    {
        Build(workflow);
        foreach (var state in Terminal)
        {
            var id = $"{type}-{state}";
            await Seed(id, type, state);
            var before = Bytes(id);

            foreach (var role in new[] { "architect", "human" })
            {
                var r = await Set(id, role, 1);

                r.Violation!.Code.ShouldBe("no-action", $"{id} {role}");
            }

            Bytes(id).ShouldBe(before);
        }
    }

    // TC-T2
    [Theory]
    [MemberData(nameof(Workflows))]
    public async Task TC_T2_other_types_have_no_such_action(string workflow)
    {
        Build(workflow);
        var seeded = new (string Id, string Type, string State)[]
        {
            ("T", "task", "backlog"), ("F", "flag", "open"), ("D", "decision", "open"), ("N", "finding", "open"),
            ("I", "improvement", "open"), ("R", "code-review", "pending"),
        };
        foreach (var (id, type, state) in seeded) await Seed(id, type, state);

        foreach (var (id, _, _) in seeded)
            foreach (var role in new[] { "architect", "human" })
            {
                var before = Bytes(id);

                var r = await Set(id, role, 1);

                r.Violation!.Code.ShouldBe("no-action", $"{id} {role}");
                Bytes(id).ShouldBe(before);
            }
    }

    // TC-O1
    [Theory]
    [MemberData(nameof(Workflows))]
    public async Task TC_O1_claim_next_takes_lower_priority_first_and_unranked_last(string workflow)
    {
        Build(workflow);
        await Seed("A", "story");
        await Seed("B", "story");
        await Seed("C", "story");
        (await Set("A", "architect", 2)).IsOk.ShouldBeTrue();
        (await Set("B", "human", 1)).IsOk.ShouldBeTrue();

        var order = new List<string>();
        foreach (var actor in new[] { "ba-1", "ba-2", "ba-3" })
            order.Add((await _world.Service.ClaimNext("business-analyst", actor, null, Ct)).Value!.Item.Id);

        order.ShouldBe(["B", "A", "C"]);
    }

    // TC-H1, TC-H2
    [Theory]
    [MemberData(nameof(Workflows))]
    public async Task TC_H1_H2_each_set_and_clear_leaves_a_history_entry_and_a_priority_set_log_action(string workflow)
    {
        Build(workflow);
        await Seed("A", "story", "defined");
        var from = DateTimeOffset.UtcNow.AddSeconds(-5);

        (await Set("A", "architect", 3, "arch-1")).IsOk.ShouldBeTrue();
        (await Set("A", "architect", null, "arch-1")).IsOk.ShouldBeTrue();

        var view = (await _world.Reader.GetItem("A", false, null, null, "architect", "arch-1", Ct)).Value!;
        view.History.Count(h => h.Role == "architect").ShouldBe(2);
        foreach (var h in view.History.Where(h => h.Role == "architect"))
        {
            h.From.ShouldBe("defined");
            h.To.ShouldBe("defined");
            h.Role.ShouldBe("architect");
            h.Actor.ShouldBe("arch-1");
            h.At.ShouldBeInRange(from, DateTimeOffset.UtcNow.AddSeconds(5));
        }

        var log = (await Stored("A")).Read<TransitionLog>().Value!.Entries;
        log.Count(e => e.Action.EndsWith("/priority-set", StringComparison.Ordinal)).ShouldBe(2);
        log.ShouldAllBe(e => e.From == "defined" && e.To == "defined");
        view.Priority.ShouldBeNull();
    }

    // TC-L1, TC-L3
    [Fact]
    public async Task TC_L1_L3_a_foreign_live_lease_does_not_refuse_and_the_lease_stays()
    {
        Build("agentworkflow.workflow.yaml");
        await Seed("A", "story", "defined", holder: "arch-9");
        var before = await Stored("A");

        var foreign = await Set("A", "architect", 2, "arch-1");
        var own = await Set("A", "architect", 4, "arch-9");

        foreign.IsOk.ShouldBeTrue(foreign.Violation?.Code + ": " + foreign.Violation?.Message);
        own.IsOk.ShouldBeTrue(own.Violation?.Code + ": " + own.Violation?.Message);
        var after = await Stored("A");
        after.State.ShouldBe("defined");
        after.Fields[LeaseFields.ClaimedBy].ShouldBe("arch-9");
        after.Fields[LeaseFields.Expires].ShouldBe(before.Fields[LeaseFields.Expires]);
        Convert.ToDouble(after.Fields["priority"]).ShouldBe(4);
    }

    // TC-L2
    [Fact]
    public async Task TC_L2_the_holder_releases_after_a_foreign_priority_set_without_reclaiming()
    {
        Build("agentworkflow.workflow.yaml");
        await Seed("A", "story", "defined", holder: "arch-9");

        (await Set("A", "architect", 2, "arch-1")).IsOk.ShouldBeTrue();
        var release = await _world.Service.Submit("A", "architect", "arch-9", "release", new Dictionary<string, object?>(), Ct);

        release.IsOk.ShouldBeTrue(release.Violation?.Code + ": " + release.Violation?.Message);
        var after = await Stored("A");
        after.State.ShouldBe("defined");
        after.Fields.GetValueOrDefault(LeaseFields.ClaimedBy).ShouldBeNull();
        Convert.ToDouble(after.Fields["priority"]).ShouldBe(2);
    }
}
