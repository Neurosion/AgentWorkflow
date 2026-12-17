using AgentWorkflow.Core.Tests;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using System.Text.Json;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// The `tags-added` / `tags-removed` moves of both sample workflows, run through the real engine on a file store.
public sealed class TagsMoveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Samples = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "samples");

    private static readonly string[] Workflows = ["agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml"];

    private static readonly Dictionary<string, AgentWorkflow.Core.Contracts.DefinitionReads> Reads = Workflows.ToDictionary(
        w => w, w => EngineWorld.Load(Path.Combine(Samples, w), catalog: Catalog()).Value!.Reads!);

    private static ICommandSource Catalog() =>
        SampleRepo.Catalog();

    // Every type and state the loaded definition declares; nothing is listed by hand.
    private static IEnumerable<string> TypesOf(string workflow) => Reads[workflow].Stages.Keys;

    private static IEnumerable<string> StatesOf(string workflow, string type) => Reads[workflow].Stages[type].Keys;

    public static TheoryData<string> WorkflowData() => new(Workflows);

    public static TheoryData<string, string> WorkflowByType()
    {
        var data = new TheoryData<string, string>();
        foreach (var wf in Workflows)
            foreach (var type in TypesOf(wf))
                data.Add(wf, type);
        return data;
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-tags").FullName;
    private FileStateStore _store = null!;
    private EngineWorld _world = null!;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private void Build(string workflow)
    {
        var catalog = Catalog();
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(Samples, workflow), catalog: catalog);
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    private async Task Seed(string id, string type, string state = "backlog", string? holder = null, string[]? tags = null, string? assignee = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type, ["title"] = id, ["description"] = "d" };
        if (tags is not null) fields["tags"] = tags.Cast<object?>().ToList();
        if (assignee is not null) fields[LeaseFields.Assignee] = assignee;
        if (holder is not null)
        {
            fields[LeaseFields.ClaimedBy] = holder;
            fields[LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(1).ToString("O");
        }

        (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private sealed class FixedActor(string role, string actor = "actor-1") : IActorContext
    {
        public Actor Actor => new(new ActorId(actor), new RoleName(role));
    }

    private Task<Outcome<AgentWorkflow.Application.Views.SubmitView>> Tag(string id, string role, string? trigger, params string[] tags) =>
        new EngineSubmitFlow(_world.Service, _world.Claims, new FixedActor(role), _world.Reader)
            .RunAsync(id, JsonSerializer.SerializeToElement(new { tags }), trigger, false, Ct);

    private async Task<string[]> Tags(string id) =>
        ((await _store.Get(id, Ct))!).Fields.TryGetValue("tags", out var v) && v is System.Collections.IEnumerable list && v is not string
            ? list.Cast<object?>().Select(o => o?.ToString() ?? "").ToArray()
            : [];

    private string Bytes(string id) => string.Concat(Directory.EnumerateFiles(Path.Combine(_dir, "items"), id + ".*").Select(File.ReadAllText));

    // TC7, TC1, TC2: every type, every state; state and lease stay
    [Theory]
    [MemberData(nameof(WorkflowByType))]
    public async Task TC7_human_and_architect_tag_every_type_in_every_state_without_touching_state_or_lease(string workflow, string type)
    {
        Build(workflow);
        foreach (var state in StatesOf(workflow, type))
            foreach (var role in new[] { "human", "architect" })
            {
                var id = $"{type}-{state}-{role}";
                await Seed(id, type, state, holder: "other-dev");
                var before = await _store.Get(id, Ct);

                var listed = (await _world.Reader.GetItem(id, false, null, null, role, "actor-1", Ct)).Value!.Moves;
                foreach (var trigger in new[] { "tags-added", "tags-removed" })
                    listed.ShouldContain(m => m.Trigger == trigger && m.Permitted && m.To == null, $"{id}: {trigger} not listed");

                var r = await Tag(id, role, "tags-added", "beta");

                r.IsOk.ShouldBeTrue($"{id}: {r.Violation?.Code}: {r.Violation?.Message}");
                var after = (await _store.Get(id, Ct))!;
                after.State.ShouldBe(state);
                after.Fields[LeaseFields.ClaimedBy].ShouldBe(before!.Fields[LeaseFields.ClaimedBy]);
                after.Fields[LeaseFields.Expires].ShouldBe(before.Fields[LeaseFields.Expires]);
                (await Tags(id)).ShouldBe(["beta"]);
            }
    }

    // TC4, TC6, TC21
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC4_TC6_remove_keeps_the_rest_and_re_adding_is_idempotent(string workflow)
    {
        Build(workflow);
        await Seed("A", "story", tags: ["beta", "docs"]);

        (await Tag("A", "architect", "tags-removed", "beta")).IsOk.ShouldBeTrue();
        (await Tags("A")).ShouldBe(["docs"]);
        (await Tag("A", "human", "tags-added", "docs")).IsOk.ShouldBeTrue();
        (await Tags("A")).ShouldBe(["docs"]);
        (await Tag("A", "human", "tags-removed", "absent")).IsOk.ShouldBeTrue();
        (await Tags("A")).ShouldBe(["docs"]);
    }

    // TC8, TC17, TC19
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC8_invalid_tags_are_refused_and_nothing_is_written(string workflow)
    {
        Build(workflow);
        await Seed("A", "story", tags: ["docs"]);
        var before = Bytes("A");

        foreach (var bad in new[] { "", " ", "\t", "\n", " beta", "beta ", "#beta", "a,b", "a b" })
        {
            var r = await Tag("A", "human", "tags-added", bad);

            r.IsOk.ShouldBeFalse(JsonSerializer.Serialize(bad));
            r.Violation!.Code.ShouldBe("schema-invalid", JsonSerializer.Serialize(bad) + ": " + r.Violation.Message);
            r.Violation.Message.ShouldContain("output-valid", Case.Insensitive, JsonSerializer.Serialize(bad));
            r.Violation.Message.ShouldContain("$.tags", Case.Insensitive, JsonSerializer.Serialize(bad));
            Bytes("A").ShouldBe(before);
        }

        var empty = await Tag("A", "human", "tags-added");
        empty.Violation!.Code.ShouldBe("schema-invalid");
        empty.Violation.Message.ShouldContain("tags");
        Bytes("A").ShouldBe(before);

        foreach (var good in new[] { "beta-1", "beta/sub", "b_2", "bêta" })
            (await Tag("A", "human", "tags-added", good)).IsOk.ShouldBeTrue(good);
    }

    // TC9
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC9_other_roles_are_refused(string workflow)
    {
        Build(workflow);
        await Seed("A", "story", tags: ["docs"]);
        var before = Bytes("A");

        var others = Reads[workflow].Access!.Declared.Where(r => r is not ("architect" or "human")).Order().ToArray();
        others.ShouldBe(["business-analyst", "code-reviewer", "dev", "qa", "security-reviewer", "spec-reviewer"]);
        foreach (var role in others)
            foreach (var trigger in new[] { "tags-added", "tags-removed" })
            {
                var r = await Tag("A", role, trigger, "docs");

                r.IsOk.ShouldBeFalse($"{role} {trigger}");
                r.Violation!.Code.ShouldBe(ViolationCode.RoleDenied, $"{role} {trigger}");
                Bytes("A").ShouldBe(before);
            }
    }

    // TC13
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC13_history_names_actor_role_trigger_and_tags_changed(string workflow)
    {
        Build(workflow);
        await Seed("A", "story");

        (await Tag("A", "human", "tags-added", "beta", "docs")).IsOk.ShouldBeTrue();
        (await Tag("A", "architect", "tags-removed", "beta")).IsOk.ShouldBeTrue();

        var view = (await _world.Reader.GetItem("A", false, null, null, "human", "actor-1", Ct)).Value!;
        var entries = view.History.Where(h => h.Trigger is not null && h.Trigger.Contains("tags-", StringComparison.Ordinal)).ToList();
        entries.Count.ShouldBe(2);
        entries[0].Role.ShouldBe("human");
        entries[0].Changes!["tags"].Added.ShouldBe(["beta", "docs"]);
        entries[1].Role.ShouldBe("architect");
        entries[1].Changes!["tags"].Removed.ShouldBe(["beta"]);
        entries.ShouldAllBe(e => e.From == "backlog" && e.To == "backlog");
    }

    // TC10
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC10_stories_are_found_and_counted_by_tag(string workflow)
    {
        Build(workflow);
        await Seed("A", "story", "done", tags: ["beta"]);
        await Seed("B", "story", "backlog", tags: ["beta", "x"]);
        await Seed("C", "story", "in-progress", tags: ["beta"]);
        await Seed("D", "story");
        await Seed("E", "story", tags: ["beta-old"]);

        var tagged = new Dictionary<string, string> { ["tags"] = "beta" };
        var found = await _world.Reader.Query(new AgentWorkflow.Application.Views.WorkItemSearch(new AgentWorkflow.Application.Views.WorkItemFilter(Parts: tagged)), "human", "actor-1", 100, Ct);
        var counted = await _world.Reader.Query(new AgentWorkflow.Application.Views.WorkItemSearch(new AgentWorkflow.Application.Views.WorkItemFilter(Parts: tagged), GroupBy: "state"), "human", "actor-1", 100, Ct);

        found.Value!.Items!.Select(i => i.Id).OrderBy(x => x).ShouldBe(["A", "B", "C"]);
        counted.Value!.Counts!.OrderBy(c => c.Key).Select(c => (c.Key, c.Count)).ShouldBe([("backlog", 1), ("done", 1), ("in-progress", 1)]);
    }

    private const string Fixture = """
        roles: [dev, architect, human]
        label: title
        actions:
          tags-added:
            roles: [ROLES]
            output: {schema: schemas/tags-edit.json, bind: {tags: {mode: add}}}
        parts:
          title: {type: string}
          tags: {type: array, title: Tags, uniqueItems: true, items: {type: string, pattern: "^[^\\s#,]+$"}, aw-edit: {replace: set, add: union, remove: except}, aw-history: true}
        types:
          a:
            initial: open
            shared:
              - in: [non-terminal, terminal]
                actions:
                  tags-added:
            states:
              open:
                actions:
                  close: {roles: dev, to: done}
              done: {}
          b:
            initial: open
            states:
              open:
                actions:
                  close: {roles: dev, to: done}
              done: {}
        """;

    // A definition of its own: the tag move is declared on type `a` only, with the given roles.
    private async Task BuildFixture(string roles)
    {
        var fx = Directory.CreateDirectory(Path.Combine(_dir, "fx")).FullName;
        Directory.CreateDirectory(Path.Combine(fx, "schemas"));
        File.Copy(Path.Combine(Samples, "schemas", "tags-edit.json"), Path.Combine(fx, "schemas", "tags-edit.json"), overwrite: true);
        File.WriteAllText(Path.Combine(fx, "workflow.yaml"), Fixture.Replace("ROLES", roles));
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(fx, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
        await Task.CompletedTask;
    }

    // TC14
    [Fact]
    public async Task TC14_a_type_without_the_tag_move_has_no_action_and_stays_unchanged()
    {
        await BuildFixture("dev, architect, human");
        await Seed("B1", "b", "open");
        var before = Bytes("B1");

        var r = await Tag("B1", "human", "tags-added", "beta");

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("no-action");
        Bytes("B1").ShouldBe(before);
    }

    // TC15
    [Fact]
    public async Task TC15_tag_roles_come_from_the_definition()
    {
        await BuildFixture("dev");
        await Seed("A1", "a", "open");
        var before = Bytes("A1");

        var denied = await Tag("A1", "architect", "tags-added", "beta");
        denied.Violation!.Code.ShouldBe(ViolationCode.RoleDenied);
        Bytes("A1").ShouldBe(before);

        (await Tag("A1", "dev", "tags-added", "beta")).IsOk.ShouldBeTrue();
        (await Tags("A1")).ShouldBe(["beta"]);
    }

    // TC1: the lease and assignee read the same through get_item before and after
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC1_tagging_leaves_state_assignee_and_lease_as_they_were(string workflow)
    {
        Build(workflow);
        await Seed("A", "story", "in-progress", holder: "other-dev", assignee: "dev");
        var before = (await _world.Reader.GetItem("A", false, null, null, "human", "actor-1", Ct)).Value!;

        (await Tag("A", "human", "tags-added", "beta")).IsOk.ShouldBeTrue();

        var after = (await _world.Reader.GetItem("A", false, null, null, "human", "actor-1", Ct)).Value!;
        before.Lease!.Live.ShouldBeTrue();
        after.State.ShouldBe(before.State);
        after.Assignee.ShouldBe("dev");
        after.Lease.ShouldBe(before.Lease);
    }

    // TC18: a duplicate in one submit is refused by the schema
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC18_duplicate_tags_in_one_submit_are_refused(string workflow)
    {
        Build(workflow);
        await Seed("A", "story");
        var before = Bytes("A");

        var r = await Tag("A", "human", "tags-added", "beta", "beta");

        r.Violation!.Code.ShouldBe("schema-invalid");
        r.Violation.Message.ShouldContain("$.tags");
        Bytes("A").ShouldBe(before);
    }

    // TC21: removing an absent tag records nothing; removing the last tag drops it from search
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC21_remove_absent_records_no_change_and_remove_last_empties_the_part(string workflow)
    {
        Build(workflow);
        await Seed("A", "story", tags: ["beta"]);

        (await Tag("A", "human", "tags-removed", "x")).IsOk.ShouldBeTrue();
        (await Tags("A")).ShouldBe(["beta"]);
        var view = (await _world.Reader.GetItem("A", false, null, null, "human", "actor-1", Ct)).Value!;
        view.History.Where(h => h.Trigger == "tags-removed").ShouldAllBe(h => h.Changes == null || !h.Changes.ContainsKey("tags") || h.Changes["tags"].Removed == null || h.Changes["tags"].Removed!.Count == 0);

        (await Tag("A", "human", "tags-removed", "beta")).IsOk.ShouldBeTrue();
        (await Tags("A")).ShouldBeEmpty();
        var tagged = new Dictionary<string, string> { ["tags"] = "beta" };
        var found = await _world.Reader.Query(new AgentWorkflow.Application.Views.WorkItemSearch(new AgentWorkflow.Application.Views.WorkItemFilter(Parts: tagged)), "human", "actor-1", 100, Ct);
        found.Value!.Items!.ShouldBeEmpty();
    }

    // TC26: tag moves are named moves; a human with several moves must name the trigger
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC26_submit_without_trigger_is_ambiguous_and_lists_the_tag_moves(string workflow)
    {
        Build(workflow);
        await Seed("A", "story");

        var r = await Tag("A", "human", null);

        r.Violation!.Code.ShouldBe(ViolationCode.AmbiguousTransition);
        r.Violation.Message.ShouldContain("tags-added");
        r.Violation.Message.ShouldContain("tags-removed");
    }

    // TC27: two concurrent adds both land, or the loser is refused loudly
    [Theory]
    [MemberData(nameof(WorkflowData))]
    public async Task TC27_concurrent_adds_lose_nothing_silently(string workflow)
    {
        Build(workflow);
        await Seed("A", "story");

        var results = await Task.WhenAll(Tag("A", "human", "tags-added", "a"), Tag("A", "human", "tags-added", "b"));

        var tags = await Tags("A");
        if (results[0].IsOk) tags.ShouldContain("a"); else results[0].Violation.ShouldNotBeNull();
        if (results[1].IsOk) tags.ShouldContain("b"); else results[1].Violation.ShouldNotBeNull();
        results.Any(r => r.IsOk).ShouldBeTrue();
    }
}
