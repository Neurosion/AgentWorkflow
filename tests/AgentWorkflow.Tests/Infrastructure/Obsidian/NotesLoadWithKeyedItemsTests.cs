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
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian;

// TC38, TC39: the note format did not change; keys and placeholders never reach a note.
public class NotesLoadWithKeyedItemsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private const string Tree = """
        id: Notes
        flag-type: flag
        roles: [dev, human]
        actions:
          claim: {roles: dev}
          plan: {roles: dev, to: working, output: {children: [step], sections: {brief: Brief}}}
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
          step:
            id-suffix: S
            file-scope: true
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
          - {name: needs, sources: [step], targets: [step], cardinality: many, cycles: false, inverse: needed-by}
        children:
          - {parent: job, child: step}
          - {parent: "*", child: flag}
        """;

    private const string Legacy = """{"children": {"step": [{"title": "First", "scope": ["src/**"], "sections": {"Description": "do it"}}, {"title": "Second", "scope": ["tests/**"]}]}}""";

    private const string Keyed = """
        {"items": [
          {"key": "a", "type": "step", "title": "First", "scope": ["src/**"], "sections": {"Description": "do it"}},
          {"key": "b", "type": "step", "title": "Second", "scope": ["tests/**"]}
        ]}
        """;

    private static FakeVault NewVault()
    {
        var vault = new FakeVault();
        vault.Reading.RelationKinds.Add("needs");
        vault.Add("J1", Notes.Typed("job", "working", $"lease:\n  owner: dev-1\n  expires: {Now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}"));
        return vault;
    }

    private static async Task Submit(FakeVault vault, string output)
    {
        var loaded = WorkflowYaml.Loaded(WorkflowYaml.Parse(Tree));
        var runtime = Substitute.For<IWorkflowRuntime>();
        runtime.Definition.Returns(loaded.Definition);
        runtime.Policy.Returns(new WorkflowPolicy(loaded.Guards));
        var time = new FakeTimeProvider(Now);
        var ops = Substitute.For<IOperationIdSource>();
        var n = 0;
        ops.Next().Returns(_ => new OperationId($"op-{++n}"));
        var submit = new Submit(
            vault.Reader(), HierarchyOptions.Default, vault.Writer(),
            new ChildIdReservation(vault.Allocator(), new IdAllocationOptions { MaxAttempts = 1 }, time, new Random(1)),
            runtime, ActorSession("dev", "dev-1"), time, ops,
            new CascadePlanner(runtime, HierarchyOptions.Default),
            new TransitionCommands(Substitute.For<ICommandCatalog>(), Substitute.For<ICommandRunner>(), new WorktreeLayout("", "task/{id}", "wt/{id}")));

        var outcome = await submit.RunAsync("J1", JsonSerializer.Deserialize<JsonElement>(output), "plan", false, Ct);

        outcome.ShouldBeOfType<Outcome<SubmitView>.Ok>(outcome is Outcome<SubmitView>.Failed f ? string.Join("; ", f.Violations.Select(v => v.Message)) : null);
    }

    // TC38
    [Fact]
    public async Task A_note_in_the_pre_change_format_loads_every_field()
    {
        var vault = new FakeVault().Add("AW-US-1-T2", Notes.Full);

        var item = (await vault.Reader().GetAsync(new("AW-US-1-T2"), Ct)).ShouldNotBeNull().Value;

        item.Title.ShouldBe("Build the reader");
        item.State.Value.ShouldBe("in-review");
        item.Parent!.Value.ShouldBe("AW-US-1");
        item.Lease.ShouldNotBeNull().Owner.Value.ShouldBe("dev-1");
        item.Scope.Globs.ShouldBe(["src/Reading/**", "tests/Reading/**"]);
        item.Relations.ShouldContain(r => r.Kind.Value == "depends-on" && r.Target.Value == "AW-US-1-T1");
        item.Relations.ShouldContain(r => r.Kind.Value == "blocks" && r.Target.Value == "AW-US-1-T3");
        item.Transitions.Count.ShouldBe(2);
        item.Activities.Count.ShouldBe(1);
    }

    // TC38
    [Fact]
    public async Task A_note_without_a_key_field_is_unaffected_by_a_key_like_property_in_its_body()
    {
        var vault = new FakeVault().Add("AW-US-1-T3", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\"") + "\n\nkey: a\n@a {@a}\n");

        var item = (await vault.Reader().GetAsync(new("AW-US-1-T3"), Ct)).ShouldNotBeNull().Value;

        item.State.Value.ShouldBe("backlog");
        item.Parent!.Value.ShouldBe("AW-US-1");
    }

    // TC39
    [Fact]
    public async Task A_keyed_submit_writes_the_same_notes_as_the_children_map()
    {
        var legacy = NewVault();
        var keyed = NewVault();

        await Submit(legacy, Legacy);
        await Submit(keyed, Keyed);

        foreach (var id in new[] { "J1-S1", "J1-S2" })
        {
            WithoutNonce(keyed.Markdown(id)).ShouldBe(WithoutNonce(legacy.Markdown(id)));
        }
    }

    // TC39
    [Fact]
    public async Task No_note_holds_a_key_or_a_placeholder_after_a_keyed_submit()
    {
        var vault = NewVault();

        await Submit(vault, """
            {"brief": "ships {@a} then {@b}",
             "items": [
              {"key": "a", "type": "step", "title": "First", "sections": {"Description": "before {@b}"}},
              {"key": "b", "type": "step", "title": "After {@a}", "needs": ["@a"]}
            ]}
            """);

        foreach (var id in new[] { "J1", "J1-S1", "J1-S2" })
        {
            var note = vault.Markdown(id).ShouldNotBeNull();
            note.ShouldNotContain("@a", Case.Sensitive, id);
            note.ShouldNotContain("@b", Case.Sensitive, id);
            note.ShouldNotContain("{@", Case.Sensitive, id);
            note.Split('\n').ShouldNotContain(l => l.StartsWith("key:", StringComparison.Ordinal), id);
        }

        vault.Markdown("J1")!.ShouldContain("ships J1-S1 then J1-S2");
        vault.Markdown("J1-S1")!.ShouldContain("before J1-S2");
        vault.Markdown("J1-S2")!.ShouldContain("title: \"After J1-S1\"");
    }

    // The create nonce is random per note; everything else must match.
    private static string WithoutNonce(string? note) =>
        string.Join('\n', note.ShouldNotBeNull().Split('\n').Where(l => !l.StartsWith("aw-create-nonce:", StringComparison.Ordinal)));
}
