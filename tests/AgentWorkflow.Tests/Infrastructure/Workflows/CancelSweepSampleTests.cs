using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

// The cancel/obsolete sweep ported to every non-reviewed kanban sample (reviewed has its own flow tests).
public class CancelSweepSampleTests
{
    private static readonly RoleName Human = new("human");

    public static TheoryData<string> Samples() => new()
    {
        "kanban.basic.workflow.yaml", "kanban.advanced.workflow.yaml", "kanban.commands.workflow.yaml",
    };

    private static WorkflowDefinition Load(string file) =>
        Loaded(Parse(File.ReadAllText(Path.Combine(SampleDir, file)), SampleDir, CommandCatalogs.Permissive())).Definition;

    private static ItemTypeDefinition Type(WorkflowDefinition d, string name) => d.Types.Single(t => t.Name.Value == name);

    private static IEnumerable<RoleName> Roles(ItemTypeDefinition type, string trigger) =>
        type.Transitions.Where(t => t.Trigger == new TriggerName(trigger)).SelectMany(t => t.Roles).Distinct();

    [Theory]
    [MemberData(nameof(Samples))]
    public void Story_cancel_is_human_only_and_sweeps_every_child_type_the_story_allows(string file)
    {
        var def = Load(file);
        var cancel = Type(def, "story").Transitions.Where(t => t.Trigger == new TriggerName("cancelled")).ToList();

        cancel.SelectMany(t => t.Roles).Distinct().ShouldBe([Human]);
        var swept = cancel.SelectMany(t => t.Effects).SelectMany(e => e.Types).ToHashSet();
        def.ChildRules.Where(r => r.Parent.Value == "story").Select(r => r.Child).ShouldAllBe(c => swept.Contains(c));
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Leaf_obsolete_is_human_or_system_only_and_terminates_children(string file)
    {
        var def = Load(file);

        foreach (var name in new[] { "task", "code-review", "security-review" }.Where(n => def.Types.Any(t => t.Name.Value == n)))
        {
            var leaf = Type(def, name);
            Roles(leaf, "obsoleted").ShouldBe([Human, WorkflowRoles.System], ignoreOrder: true, customMessage: name);
            leaf.Transitions.Where(t => t.Trigger == new TriggerName("obsoleted")).ShouldAllBe(t => t.Effects.Count > 0, name);
        }
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Story_gates_and_advance_count_obsolete_children_and_obsolete_does_not_satisfy_dependencies(string file)
    {
        var def = Load(file);
        var done = new StateSelector.States([new("done"), new("obsolete")]);

        def.Gates.Where(g => g.ParentType.Value == "story" && g.To.Contains(new StateName("done")) && g.ChildTypes.Contains(new ItemTypeName("task")))
            .ShouldHaveSingleItem().Selector.ShouldBe(done);
        def.Advances.Single(a => a.ChildType.Value == "task").Selector.ShouldBe(done);
        Type(def, "task").States.Single(s => s.Name.Value == "obsolete").SatisfiesDependencies.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Cascade_step_limit_is_200(string file) => Load(file).Cascade.MaxSteps.ShouldBe(200);

    [Theory]
    [MemberData(nameof(Samples))]
    public void A_finding_awaiting_a_decision_can_be_cancelled_by_human_or_system(string file) =>
        Type(Load(file), "finding").Transitions
            .Where(t => t.From == new StateName("awaiting-decision") && t.Trigger == new TriggerName("cancelled"))
            .SelectMany(t => t.Roles).ShouldBe([Human, WorkflowRoles.System], ignoreOrder: true);

    [Fact]
    public void Commands_design_review_bounce_sweeps_the_stale_planned_children()
    {
        var bounce = Type(Load("kanban.commands.workflow.yaml"), "story").Transitions
            .Single(t => t.From == new StateName("design-review") && t.Trigger == new TriggerName("changes-requested"));

        bounce.Effects.ShouldHaveSingleItem().Types.Select(t => t.Value).ShouldBe(["task", "code-review", "security-review"]);
    }

    // superseded exists only from open; wont-fix is reachable from every live routed state, which the sweep needs.
    [Fact]
    public void Advanced_sweeps_flags_to_wont_fix_from_every_live_state()
    {
        var flag = Type(Load("kanban.advanced.workflow.yaml"), "flag");

        foreach (var state in flag.States.Where(s => s.Kind == StateKind.Normal))
        {
            flag.Transitions.Where(t => t.From == state.Name && t.Trigger == new TriggerName("wont-fix")).SelectMany(t => t.Roles)
                .ShouldBe([Human, WorkflowRoles.System], ignoreOrder: true, customMessage: state.Name.Value);
        }
    }
}
