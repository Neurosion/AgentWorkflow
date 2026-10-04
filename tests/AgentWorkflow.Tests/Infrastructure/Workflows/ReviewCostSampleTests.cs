using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;
using PolicySample = AgentWorkflow.Tests.Domain.Policy.Sample;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

// TC19-TC23 of AGENTWF-US-027-T4: every shipped kanban caps its review bounces and routes docs-only tasks past review.
public class ReviewCostSampleTests
{
    private const string DocsSet = "docs: [\"docs/**/*.md\", \"*.md\"]";
    private static readonly DateTimeOffset Now = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly StateName AwaitingDecision = new("awaiting-decision");

    public static TheoryData<string, int> Samples() => new()
    {
        { "kanban.basic.workflow.yaml", 3 },
        { "kanban.advanced.workflow.yaml", 3 },
        { "kanban.commands.workflow.yaml", 7 },
        { "kanban.reviewed.workflow.yaml", 7 },
    };

    public static TheoryData<string> Files() => new() { "kanban.basic.workflow.yaml", "kanban.advanced.workflow.yaml", "kanban.commands.workflow.yaml", "kanban.reviewed.workflow.yaml" };

    private static LoadedWorkflow Load(string file, Func<string, string>? edit = null) =>
        Loaded(Parse(edit?.Invoke(File.ReadAllText(Path.Combine(SampleDir, file))) ?? File.ReadAllText(Path.Combine(SampleDir, file)), SampleDir, CommandCatalogs.Permissive()));

    private static ItemTypeDefinition Task(LoadedWorkflow w) => w.Definition.Types.Single(t => t.Name.Value == "task");

    private static IEnumerable<(ItemTypeDefinition Type, TransitionDefinition Bounce)> Bounces(LoadedWorkflow w) =>
        w.Definition.Types.SelectMany(t => t.Transitions.Where(x => x.Trigger.Value == "changes-requested").Select(x => (t, x)));

    private static GuardRef Guard(TransitionDefinition t, string name) => t.Guards.Single(g => g.Name == name);

    // The guards that judge the stored item alone, which is all the cap and the route need.
    private static IReadOnlyList<Violation> Blockers(LoadedWorkflow w, TransitionDefinition t, WorkItem item) =>
    [
        .. t.Guards.Select(w.Guards.Resolve).Where(g => !g.ReadsOutput).SelectMany(g =>
            g.Check(new GuardContext(w.Definition, PolicySample.Ctx(item), new Actor(new ActorId("a-1"), t.Roles[0]), t, StageOutput.Empty, Now))),
    ];

    private static WorkItem Entered(ItemTypeDefinition type, StateName state, int times, IEnumerable<string>? scope = null) =>
        new(new WorkItemId("S-T1"), type.Name, "t", state, scope: new FileScope(scope ?? []),
            transitions: Enumerable.Range(0, times).Select(_ => new TransitionRecord(new StateName("backlog"), state, new RoleName("dev"), new ActorId("d-1"), Now)));

    // TC19
    [Theory]
    [MemberData(nameof(Samples))]
    public void Every_bounce_is_capped_and_has_an_escalation_that_opens_at_the_cap(string file, int bounces)
    {
        var w = Load(file);

        Bounces(w).Count().ShouldBe(bounces);
        foreach (var (type, bounce) in Bounces(w))
        {
            var escalated = type.Transitions.Single(t => t.From == bounce.From && t.Trigger.Value == "escalated");
            var where = $"{type.Name} {bounce.From}";
            escalated.Target.ShouldBe(new TransitionTarget.State(AwaitingDecision), where);
            escalated.Roles.ShouldBe(bounce.Roles, where);
            Guard(bounce, EntriesGuard.MaxName).Args.ShouldBe([bounce.From.Value, "3"], where);
            Guard(escalated, EntriesGuard.MinName).Args.ShouldBe([bounce.From.Value, "3"], where);

            Blockers(w, bounce, Entered(type, bounce.From, 2)).ShouldBeEmpty(where);
            Blockers(w, bounce, Entered(type, bounce.From, 3)).ShouldNotBeEmpty(where);
            Blockers(w, escalated, Entered(type, bounce.From, 2)).ShouldNotBeEmpty(where);
            Blockers(w, escalated, Entered(type, bounce.From, 3)).ShouldBeEmpty(where);
        }
    }

    // TC20
    [Fact]
    public void The_cap_is_data_so_a_changed_value_applies_without_code()
    {
        var w = Load("kanban.basic.workflow.yaml", t => t.Replace("[in-review, 3]", "[in-review, 5]"));
        var bounce = Task(w).Transitions.Single(t => t.From.Value == "in-review" && t.Trigger.Value == "changes-requested");

        Blockers(w, bounce, Entered(Task(w), bounce.From, 4)).ShouldBeEmpty();
        Blockers(w, bounce, Entered(Task(w), bounce.From, 5)).ShouldNotBeEmpty();
    }

    // TC21, TC22
    [Theory]
    [MemberData(nameof(Files))]
    public void A_docs_only_scope_takes_the_light_route_and_a_code_scope_the_full_route(string file)
    {
        var w = Load(file);
        var light = Task(w).Transitions.Single(t => t.Trigger.Value == "submitted-light");
        var full = Task(w).Transitions.Single(t => t.Trigger.Value == "submitted");
        var backlog = new StateName("backlog");

        light.Target.ShouldBe(new TransitionTarget.State(new StateName("done")));
        full.Target.ShouldBe(new TransitionTarget.State(new StateName("in-review")));

        var docs = Entered(Task(w), backlog, 0, ["docs/guide.md", "README.md"]);
        Blockers(w, light, docs).ShouldBeEmpty();
        Blockers(w, full, docs).ShouldNotBeEmpty();

        var code = Entered(Task(w), backlog, 0, ["docs/guide.md", "src/Foo.cs"]);
        Blockers(w, light, code).ShouldNotBeEmpty();
        Blockers(w, full, code).ShouldBeEmpty();

        var undeclared = Entered(Task(w), backlog, 0);
        Blockers(w, light, undeclared).ShouldNotBeEmpty();
        Blockers(w, full, undeclared).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void A_code_glob_under_docs_is_not_documentation(string file)
    {
        var w = Load(file);
        var light = Task(w).Transitions.Single(t => t.Trigger.Value == "submitted-light");

        Blockers(w, light, Entered(Task(w), new StateName("backlog"), 0, ["docs/**/*.cs"])).ShouldNotBeEmpty();
    }

    // TC23
    [Fact]
    public void A_changed_path_set_changes_the_routing()
    {
        var w = Load("kanban.basic.workflow.yaml", t => t.Replace(DocsSet, "docs: [\"src/**/*.cs\"]"));
        var light = Task(w).Transitions.Single(t => t.Trigger.Value == "submitted-light");
        var full = Task(w).Transitions.Single(t => t.Trigger.Value == "submitted");
        var item = Entered(Task(w), new StateName("backlog"), 0, ["src/Foo.cs"]);

        Blockers(w, light, item).ShouldBeEmpty();
        Blockers(w, full, item).ShouldNotBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void Both_routes_take_the_same_output_so_the_dev_submits_alike(string file)
    {
        var w = Load(file);

        var light = Task(w).Transitions.Single(t => t.Trigger.Value == "submitted-light").Output;
        var full = Task(w).Transitions.Single(t => t.Trigger.Value == "submitted").Output;

        light.Sections.ShouldBe(full.Sections);
        light.Activities.ShouldBe(full.Activities);
        light.Resolves.ShouldBe(full.Resolves);
        light.Relations.ShouldBe(full.Relations);
        light.Children.ShouldBe(full.Children);
    }
}
