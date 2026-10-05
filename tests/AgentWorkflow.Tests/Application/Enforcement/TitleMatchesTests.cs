using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Application.Ids;
using AgentWorkflow.Application.Worktrees;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Enforcement;

// TC32-TC36: a new entry repeating an open same-type title is warned about, never refused.
public class TitleMatchesTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private const string Tree = """
        id: Titles
        flag-type: flag
        roles: [dev, human]
        actions:
          claim: {roles: dev}
          plan: {roles: dev, to: working, output: {children: [decision, step]}}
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
        children:
          - {parent: job, child: decision}
          - {parent: job, child: step}
          - {parent: "*", child: flag}
        """;

    private readonly FakeVault _vault = new();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly IWorkflowRuntime _runtime = Runtime();
    private int _ops;

    private static IWorkflowRuntime Runtime()
    {
        var loaded = WorkflowYaml.Loaded(WorkflowYaml.Parse(Tree));
        var runtime = Substitute.For<IWorkflowRuntime>();
        runtime.Definition.Returns(loaded.Definition);
        runtime.Policy.Returns(new WorkflowPolicy(loaded.Guards));
        return runtime;
    }

    private static readonly ItemTypeName Step = new("step");
    private static readonly ItemTypeName Decision = new("decision");

    private TitleMatchesTests Item(string id, string type, string status, string title)
    {
        _vault.Add(id, Notes.With($"type: {type}\nstatus: {status}\ntitle: {title}\nparent: \"[[J1]]\""));
        return this;
    }

    private static ChildDraft Draft(string title, ItemTypeName? type = null, string? key = null) =>
        new(type ?? Step, title, new(type == Decision ? "pending" : "todo"), new("J1"), new(new("op-1"), new("working")), FileScope.Empty, [], [], key);

    private Task<IReadOnlyList<WarningView>> Find(IReadOnlyList<ChildDraft> drafts, params WorkItemId[] exclude) =>
        TitleMatches.FindAsync(_vault.Reader(), _runtime.Definition, drafts, exclude, Ct);

    private int Searches() => _vault.Handler.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/search/", StringComparison.Ordinal));

    // TC32
    [Fact]
    public async Task A_new_entry_repeating_an_open_same_type_title_warns_with_the_matching_id()
    {
        Item("J1-S1", "step", "todo", "Fix login");

        var warning = (await Find([Draft("Fix login", key: "a")])).ShouldHaveSingleItem();

        (warning.Entry, warning.Matches).ShouldBe(("a", "J1-S1"));
        warning.Message.ShouldContain("J1-S1");
    }

    // TC33
    [Theory]
    [InlineData("FIX LOGIN")]
    [InlineData("  fix   login ")]
    [InlineData("Fix\tlogin")]
    public async Task Matching_ignores_case_and_whitespace(string title)
    {
        Item("J1-S1", "step", "todo", "Fix  Login");

        (await Find([Draft(title)])).ShouldHaveSingleItem().Matches.ShouldBe("J1-S1");
    }

    // TC34
    [Fact]
    public async Task A_terminal_state_or_another_type_does_not_warn()
    {
        Item("J1-S1", "step", "done", "Fix login").Item("J1-D1", "decision", "pending", "Fix login");

        (await Find([Draft("Fix login")])).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_different_title_does_not_warn()
    {
        Item("J1-S1", "step", "todo", "Fix login");

        (await Find([Draft("Fix logout")])).ShouldBeEmpty();
    }

    // TC34
    [Fact]
    public async Task An_open_item_of_another_queried_type_with_the_same_title_does_not_warn()
    {
        Item("J1-D1", "decision", "pending", "Fix login");

        (await Find([Draft("Fix login"), Draft("Other", Decision)])).ShouldBeEmpty();
    }

    // TC33
    [Fact]
    public async Task Removing_the_space_between_words_is_a_different_title()
    {
        Item("J1-S1", "step", "todo", "Fix login");

        (await Find([Draft("Fixlogin")])).ShouldBeEmpty();
    }

    // TC35
    [Fact]
    public async Task A_revised_child_is_never_matched()
    {
        Item("J1-S1", "step", "todo", "Fix login");

        (await Find([Draft("Fix login")], new WorkItemId("J1-S1"))).ShouldBeEmpty();
    }

    // TC35
    [Fact]
    public async Task Entries_of_one_submit_do_not_match_each_other()
    {
        (await Find([Draft("Same", key: "a"), Draft("Same", key: "b")])).ShouldBeEmpty();
    }

    // TC36
    [Fact]
    public async Task One_query_serves_every_entry_of_every_type()
    {
        Item("J1-S1", "step", "todo", "One").Item("J1-D1", "decision", "pending", "Two");
        var (start, middle) = (Searches(), 0);
        await Find([Draft("One")]);
        (middle, var single) = (Searches(), Searches() - start);

        var warnings = await Find([Draft("One"), Draft("Two", Decision), Draft("Three"), Draft("Four", Decision)]);

        (Searches() - middle).ShouldBe(single);
        warnings.Select(w => w.Matches).ShouldBe(["J1-S1", "J1-D1"]);
    }

    [Fact]
    public async Task No_entries_means_no_query()
    {
        var before = Searches();

        (await Find([])).ShouldBeEmpty();

        Searches().ShouldBe(before);
    }

    // TC32
    [Fact]
    public async Task A_submit_reports_the_warning_and_still_stores_the_entry()
    {
        Item("J1-S1", "step", "todo", "Fix login");
        _vault.Add("J1", Notes.Typed("job", "working", $"lease:\n  owner: dev-1\n  expires: {Now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}"));
        var ops = Substitute.For<IOperationIdSource>();
        ops.Next().Returns(_ => new OperationId($"op-{++_ops}"));
        var submit = new Submit(
            _vault.Reader(), HierarchyOptions.Default, _vault.Writer(),
            new ChildIdReservation(_vault.Allocator(), new IdAllocationOptions { MaxAttempts = 1 }, _time, new Random(1)),
            _runtime, ActorSession("dev", "dev-1"), _time, ops,
            new CascadePlanner(_runtime, HierarchyOptions.Default),
            new TransitionCommands(Substitute.For<ICommandCatalog>(), Substitute.For<ICommandRunner>(), new WorktreeLayout("", "task/{id}", "wt/{id}")));

        var outcome = await submit.RunAsync("J1", JsonSerializer.Deserialize<JsonElement>("""{"children": {"step": [{"title": "fix  LOGIN"}]}}"""), "plan", false, Ct);

        var view = outcome.ShouldBeOfType<Outcome<SubmitView>.Ok>(outcome is Outcome<SubmitView>.Failed f ? string.Join("; ", f.Violations.Select(v => v.Message)) : null).Value;
        view.Created.ShouldBe(["J1-S2"]);
        view.Warnings.ShouldHaveSingleItem().Matches.ShouldBe("J1-S1");
        _vault.Markdown("J1-S2").ShouldNotBeNull();
    }
}
