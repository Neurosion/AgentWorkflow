using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Application.Ids;
using AgentWorkflow.Application.Worktrees;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Enforcement;

// TC02, TC09, TC11, TC13, TC21, TC25-TC27, TC30, TC31, TC37, TC43-TC45, TC48, TC49:
// ids, links and writes of a keyed `items` submit, over the real reader, writer and allocator against the fake vault.
public class SubmitKeyedItemsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private const string Tree = """
        id: Keyed
        flag-type: flag
        roles: [dev, human]
        actions:
          claim: {roles: dev}
          plan: {roles: dev, to: working, output: {children: [decision, step], sections: {brief: Brief}}}
          note: {roles: dev, to: working, output: {sections: {brief: Brief}}}
          link: {roles: dev, to: working, output: {children: [step], relations: [needs]}}
        types:
          job:
            id-suffix: J
            initial: open
            states:
              open:
                actions:
                  claim: {to: working}
              working:
                actions:
                  plan:
                  note:
                  link:
          decision:
            id-suffix: D
            initial: pending
            states:
              pending:
                actions:
                  answer: {roles: human, to: answered}
              answered: {kind: terminal, satisfies-dependencies: true}
          step:
            id-suffix: S
            initial: todo
            states:
              todo:
                actions:
                  finish: {roles: dev, to: done}
              done: {kind: terminal, satisfies-dependencies: true}
          flag:
            id-suffix: F
            initial: open
            states:
              open:
                actions:
                  resolve: {roles: dev, to: closed}
              closed: {kind: terminal}
        links:
          - {name: needs, sources: [step, decision, job], targets: [step, decision, job], cardinality: many, cycles: false, inverse: needed-by}
        children:
          - {parent: job, child: decision}
          - {parent: job, child: step}
          - {parent: decision, child: step}
          - {parent: "*", child: flag}
        """;

    private readonly FakeVault _vault = new();
    private readonly FakeTimeProvider _time = new(Now);
    private IWorkflowRuntime _runtime = Runtime(Tree);
    private int _ops;

    private static IWorkflowRuntime Runtime(string yaml)
    {
        var loaded = WorkflowYaml.Loaded(WorkflowYaml.Parse(yaml));
        var runtime = Substitute.For<IWorkflowRuntime>();
        runtime.Definition.Returns(loaded.Definition);
        runtime.Policy.Returns(new WorkflowPolicy(loaded.Guards));
        return runtime;
    }

    private SubmitKeyedItemsTests Job(params string[] extra)
    {
        _vault.Reading.RelationKinds.Add("needs");
        _vault.Add("J1", Notes.Typed("job", "working", string.Join('\n', [$"lease:\n  owner: dev-1\n  expires: {Now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}", .. extra])));
        return this;
    }

    private Submit Submitter()
    {
        var ops = Substitute.For<IOperationIdSource>();
        ops.Next().Returns(_ => new OperationId($"op-{++_ops}"));
        return new Submit(
            _vault.Reader(), HierarchyOptions.Default, _vault.Writer(),
            new ChildIdReservation(_vault.Allocator(), new IdAllocationOptions { MaxAttempts = 1 }, _time, new Random(1)),
            _runtime, ActorSession("dev", "dev-1"), _time, ops,
            new CascadePlanner(_runtime, HierarchyOptions.Default),
            new TransitionCommands(Substitute.For<ICommandCatalog>(), Substitute.For<ICommandRunner>(), new WorktreeLayout("", "task/{id}", "wt/{id}")));
    }

    private Task<Outcome<SubmitView>> Plan(string output, string trigger = "plan") =>
        Submitter().RunAsync("J1", JsonSerializer.Deserialize<JsonElement>(output), trigger, false, Ct);

    private async Task<SubmitView> Planned(string output)
    {
        var outcome = await Plan(output);
        return outcome.ShouldBeOfType<Outcome<SubmitView>.Ok>(outcome is Outcome<SubmitView>.Failed f ? string.Join("; ", f.Violations.Select(v => v.Message)) : null).Value;
    }

    private static IReadOnlyList<Violation> Refused(Outcome<SubmitView> outcome) =>
        outcome.ShouldBeOfType<Outcome<SubmitView>.Failed>().Violations;

    private async Task<WorkItem> Stored(string id) => (await _vault.Reader().GetAsync(new(id), Ct)).ShouldNotBeNull().Value;

    private string Doc(string id) => _vault.Markdown(id) ?? "";

    private static string PathOf(RecordedRequest r) => Uri.UnescapeDataString(r.Uri.AbsolutePath);

    private static bool IsReservation(RecordedRequest r) => r.Method.Method == "PATCH" && r.Body.Contains("\"next-child\"", StringComparison.Ordinal);

    private static bool IsPatchOfJob(RecordedRequest r) => r.Method.Method == "PATCH" && PathOf(r).EndsWith("/J1.md", StringComparison.Ordinal);

    private static HttpResponseMessage Stale() => FakeObsidianHandler.Response(System.Net.HttpStatusCode.PreconditionFailed, """{"errorCode":41200}""");

    // TC02
    [Fact]
    public async Task Entries_of_mixed_types_take_ids_from_one_reservation_per_type_suffix()
    {
        Job();

        var view = await Planned("""
            {"items": [
              {"key": "a", "type": "decision", "title": "A"},
              {"key": "b", "type": "step", "title": "B"},
              {"key": "c", "type": "decision", "title": "C"}
            ]}
            """);

        view.Created.ShouldBe(["J1-D1", "J1-S1", "J1-D2"]);
        (await Stored("J1-D2")).Title.ShouldBe("C");
        Doc("J1").ShouldContain("next-child");
    }

    // TC09
    [Fact]
    public async Task A_child_of_a_key_takes_its_id_from_the_new_parent()
    {
        Job();

        var view = await Planned("""
            {"items": [
              {"key": "d", "type": "decision", "title": "D"},
              {"key": "s1", "type": "step", "title": "S1", "parent": "@d"},
              {"key": "s2", "type": "step", "title": "S2", "parent": "@d"},
              {"key": "e", "type": "decision", "title": "E"},
              {"key": "s3", "type": "step", "title": "S3", "parent": "@e"}
            ]}
            """);

        view.Created.ShouldBe(["J1-D1", "J1-D1-S1", "J1-D1-S2", "J1-D2", "J1-D2-S1"]);
        (await Stored("J1-D1-S2")).Parent!.Value.ShouldBe("J1-D1");
        (await Stored("J1-D2-S1")).Parent!.Value.ShouldBe("J1-D2");
    }

    // TC11
    [Fact]
    public async Task A_link_by_key_is_stored_as_the_allocated_id()
    {
        Job();

        await Planned("""
            {"items": [
              {"key": "a", "type": "step", "title": "A"},
              {"key": "b", "type": "step", "title": "B", "needs": ["@a"]}
            ]}
            """);

        (await Stored("J1-S2")).Relations.ShouldBe([new Relation(new("needs"), new("J1-S1"))]);
        Doc("J1-S2").ShouldNotContain("@");
    }

    // TC13
    [Theory]
    [InlineData("""{"key": "a", "type": "step", "title": "A"}""")]
    [InlineData("""{"key": "a", "type": "step", "title": "A", "parent": "J1"}""")]
    public async Task A_missing_parent_or_the_submitting_items_own_id_files_the_entry_under_it(string entry)
    {
        Job();

        (await Planned($$"""{"items": [{{entry}}]}""")).Created.ShouldBe(["J1-S1"]);

        (await Stored("J1-S1")).Parent!.Value.ShouldBe("J1");
    }

    // TC21
    [Fact]
    public async Task Markers_expand_in_titles_sections_and_the_items_own_sections()
    {
        Job();

        await Planned("""
            {"brief": "Start with {@a}, then {@b}; keep \\{@a} literal.",
             "items": [
              {"key": "a", "type": "step", "title": "First"},
              {"key": "b", "type": "step", "title": "After {@a}", "sections": {"Notes": "needs {@a}"}}
            ]}
            """);

        (await Stored("J1-S2")).Title.ShouldBe("After J1-S1");
        (await Stored("J1-S2")).Sections[new("Notes")].ShouldBe("needs J1-S1");
        (await Stored("J1")).Sections[new("Brief")].ShouldBe("Start with J1-S1, then J1-S2; keep {@a} literal.");
    }

    // TC25
    [Theory]
    [InlineData("""{"items": [{"key": "a", "type": "step", "title": "A", "needs": ["@nope"]}]}""")]
    [InlineData("""{"items": [{"key": "a", "type": "step", "title": "A"}, {"key": "a", "type": "step", "title": "B"}]}""")]
    [InlineData("""{"items": [{"key": "a", "type": "step", "title": "A", "needs": ["@b"]}, {"key": "b", "type": "step", "title": "B", "needs": ["@a"]}]}""")]
    [InlineData("""{"items": [{"key": "a", "type": "step", "title": "A", "parent": "@b"}, {"key": "b", "type": "decision", "title": "B", "parent": "@a"}]}""")]
    public async Task An_invalid_entry_changes_nothing(string output)
    {
        Job();
        var before = _vault.Markdown("J1");
        var writes = _vault.Writes.Count();

        Refused(await Plan(output)).ShouldNotBeEmpty();

        _vault.Markdown("J1").ShouldBe(before);
        _vault.Writes.Count().ShouldBe(writes);
    }

    // TC26
    [Fact]
    public async Task No_write_leaves_an_unresolved_placeholder_and_every_link_target_exists_at_the_end()
    {
        Job();
        var unresolved = new List<string>();
        _vault.Intercept = r =>
        {
            if (r.Method.Method != "GET" && (r.Body.Contains("[[@", StringComparison.Ordinal) || r.Body.Contains("{@", StringComparison.Ordinal)))
            {
                unresolved.Add(PathOf(r));
            }

            return null;
        };

        var view = await Planned("""
            {"brief": "see {@c}",
             "items": [
              {"key": "a", "type": "step", "title": "A", "needs": ["@b", "@c"]},
              {"key": "b", "type": "step", "title": "B", "needs": ["@c"]},
              {"key": "c", "type": "decision", "title": "C"}
            ]}
            """);

        unresolved.ShouldBeEmpty();
        foreach (var id in view.Created)
        {
            foreach (var relation in (await Stored(id)).Relations)
            {
                Doc(relation.Target.Value).ShouldNotBeEmpty();
            }
        }
    }

    // TC27
    [Fact]
    public async Task A_failing_final_item_save_commits_nothing_and_names_each_created_child()
    {
        Job();
        _vault.Intercept = r => IsPatchOfJob(r) && !IsReservation(r) ? Stale() : null;

        var violations = Refused(await Plan("""
            {"brief": "x", "items": [{"key": "a", "type": "step", "title": "A"}, {"key": "b", "type": "step", "title": "B", "parent": "J1"}]}
            """));

        violations.Where(v => v.Code == ViolationCode.UncommittedChild).Select(v => v.Target).ShouldBe(["J1-S1", "J1-S2"], ignoreOrder: true);
        (await Stored("J1")).Sections.ShouldNotContainKey(new("Brief"));
    }

    // TC30
    [Fact]
    public async Task The_legacy_children_map_still_creates_children()
    {
        Job();

        (await Planned("""{"children": {"decision": [{"title": "Which store?"}], "step": [{"title": "Do"}]}}""")).Created.ShouldBe(["J1-D1", "J1-S1"]);
    }

    // TC31
    [Fact]
    public async Task A_revised_child_keeps_its_id_while_a_keyed_entry_is_added()
    {
        Job();
        await Planned("""{"items": [{"key": "a", "type": "decision", "title": "Old"}]}""");

        var view = await Planned("""
            {"items": [
              {"id": "J1-D1", "type": "decision", "title": "Renamed"},
              {"key": "a", "type": "decision", "title": "New"}
            ]}
            """);

        view.Created.ShouldBe(["J1-D2"]);
        (await Stored("J1-D1")).Title.ShouldBe("Renamed");
        (await Stored("J1-D2")).Title.ShouldBe("New");
    }

    // TC37
    [Fact]
    public async Task A_workflow_with_a_new_item_type_is_accepted_without_product_changes()
    {
        _runtime = Runtime(Tree
            .Replace("types:\n", "types:\n  gizmo:\n    id-suffix: G\n    initial: new\n    states:\n      new: {kind: terminal, satisfies-dependencies: true}\n")
            .Replace("children: [decision, step]", "children: [decision, step, gizmo]")
            .Replace("children:\n  - {parent: job, child: decision}", "children:\n  - {parent: job, child: gizmo}\n  - {parent: job, child: decision}"));
        Job();

        (await Planned("""{"items": [{"key": "g", "type": "gizmo", "title": "G"}]}""")).Created.ShouldBe(["J1-G1"]);
    }

    // TC43
    [Fact]
    public async Task Top_level_entries_share_one_reservation_and_nested_ones_reserve_nothing()
    {
        Job();

        await Planned("""
            {"items": [
              {"key": "a", "type": "decision", "title": "A"},
              {"key": "b", "type": "step", "title": "B"},
              {"key": "c", "type": "step", "title": "C", "parent": "@a"},
              {"key": "d", "type": "step", "title": "D", "parent": "@a"}
            ]}
            """);

        _vault.Writes.Count(IsReservation).ShouldBe(1);
        (await Planned("""{"items": [{"key": "e", "type": "step", "title": "E"}]}""")).Created.ShouldBe(["J1-S2"]); // nested ids did not advance the item counter
    }

    // TC44
    [Fact]
    public async Task A_new_parents_counter_stays_unwritten_and_the_next_submit_continues_after_its_children()
    {
        Job();
        await Planned("""{"items": [{"key": "d", "type": "decision", "title": "D"}, {"key": "s", "type": "step", "title": "S", "parent": "@d"}]}""");

        Doc("J1-D1").ShouldNotContain("next-child");

        (await Planned("""{"items": [{"key": "d", "type": "decision", "title": "D"}]}""")).Created.ShouldBe(["J1-D2"]);
    }

    // TC45
    [Fact]
    public async Task A_child_listed_before_its_parent_is_still_stored_after_it()
    {
        Job();
        var order = new List<string>();
        _vault.Intercept = r =>
        {
            if (r.Method.Method != "GET")
            {
                order.Add(PathOf(r) + string.Join(' ', r.Headers.Values));
            }

            return null;
        };

        var view = await Planned("""
            {"items": [
              {"key": "s", "type": "step", "title": "S", "parent": "@d"},
              {"key": "d", "type": "decision", "title": "D"}
            ]}
            """);

        view.Created.ShouldBe(["J1-D1", "J1-D1-S1"]);
        order.FindIndex(w => w.Contains("J1-D1-S1", StringComparison.Ordinal)).ShouldBeGreaterThan(order.FindIndex(w => w.Contains("J1-D1.md", StringComparison.Ordinal)));
    }

    // TC48
    [Fact]
    public async Task A_key_reused_in_a_later_submit_gets_fresh_ids()
    {
        Job();
        const string Output = """{"items": [{"key": "a", "type": "step", "title": "Again"}]}""";

        (await Planned(Output)).Created.ShouldBe(["J1-S1"]);
        (await Planned(Output)).Created.ShouldBe(["J1-S2"]);
    }

    // TC49
    [Fact]
    public async Task A_child_save_failing_midway_leaves_the_item_unwritten_and_no_child_committed()
    {
        Job();
        _vault.Intercept = r => r.Method.Method == "MOVE" && r.Headers["Destination"].Contains("J1-S2", StringComparison.Ordinal) ? FakeObsidianHandler.Response(System.Net.HttpStatusCode.Conflict) : null;

        Refused(await Plan("""
            {"brief": "x", "items": [{"key": "a", "type": "step", "title": "A"}, {"key": "b", "type": "step", "title": "B"}]}
            """)).ShouldNotBeEmpty();

        var item = await Stored("J1");
        item.Transitions.ShouldBeEmpty();
        item.Sections.ShouldNotContainKey(new("Brief"));
        _vault.Markdown("J1-S2").ShouldBeNull();
    }

    [Fact]
    public async Task A_section_marker_without_items_is_refused_not_thrown()
    {
        Job();

        var violations = Refused(await Plan("""{"brief": "see {@x} and {@link}"}""", "note"));

        violations.ShouldContain(v => v.Message.Contains("{@x}", StringComparison.Ordinal) && v.Target == "Brief");
        (await Stored("J1")).Transitions.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_escaped_marker_without_items_is_stored_verbatim()
    {
        Job();
        var text = $"keep {(char)92}{{@x}}";

        var outcome = await Plan(System.Text.Json.JsonSerializer.Serialize(new { brief = text }), "note");
        outcome.ShouldBeOfType<Outcome<SubmitView>.Ok>();

        (await Stored("J1")).Sections[new("Brief")].ShouldBe(text);
    }

    [Fact]
    public async Task A_key_reference_in_top_level_relations_is_refused_not_stored_literally()
    {
        Job();

        var violations = Refused(await Plan("""{"items": [{"key": "k", "type": "step", "title": "K"}], "relations": {"needs": ["@k"]}}""", "link"));

        violations.ShouldNotBeEmpty();
        _vault.Markdown("J1-S1").ShouldBeNull();
        Doc("J1").ShouldNotContain("@k");
    }

    [Fact]
    public async Task A_key_reference_in_a_legacy_child_link_is_refused_not_stored_literally()
    {
        Job();

        var violations = Refused(await Plan("""{"items": [{"key": "k", "type": "step", "title": "K"}], "children": {"step": [{"title": "S", "needs": ["@k"]}]}}"""));

        violations.ShouldNotBeEmpty();
        _vault.Markdown("J1-S1").ShouldBeNull();
    }

    [Fact]
    public void A_work_item_refuses_an_unresolved_key_as_a_relation_target()
    {
        var result = new WorkItem(new WorkItemId("J1"), new ItemTypeName("job"), "t", new StateName("working")).SetRelations(new RelationKind("needs"), [new WorkItemId("@k")]);

        result.ShouldBeOfType<Outcome<IReadOnlyList<Relation>>.Failed>();
    }
}
