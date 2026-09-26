using System.Reflection;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class DefinitionSchemaTests
{
    [Fact]
    public void Minimal_definition_loads() =>
        Loaded(Parse(Minimal)).Definition.Types.Count.ShouldBe(2);

    // TP-51
    [Theory]
    [InlineData("    initial: open\n    states:\n      - open\n      - {name: done", "    bogus: 1\n    initial: open\n    states:\n      - open\n      - {name: done", "types.story.bogus", "unknown key")]
    [InlineData("    initial: open\n    states:\n      - open\n      - {name: done", "    states:\n      - open\n      - {name: done", "types.story", "initial")]
    [InlineData("id: mini", "id: [mini]", "id", "string")]
    [InlineData("{name: done, kind: terminal, satisfies-dependencies: true}", "{name: done, kind: terminal, satisfies-dependencies: maybe}", "types.story.states[1].satisfies-dependencies", "boolean")]
    public void Schema_violation_fails_load_naming_the_yaml_path(string from, string to, string path, string message)
    {
        var violations = Failures(Parse(Mutate(Minimal, from, to)));

        var violation = violations.ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.SchemaInvalid);
        violation.Target.ShouldBe(path);
        violation.Message.ShouldContain(message, Case.Insensitive);
        violation.Message.ShouldContain("line ");
    }

    // TP-51: every schema violation at once.
    [Fact]
    public void Several_schema_violations_are_reported_together()
    {
        var yaml = Mutate(Mutate(Minimal, "id: mini", "id: [mini]"), "trigger: finish", "trigger: finish, colour: red");

        Failures(Parse(yaml)).Select(v => v.Target).ShouldBe(["id", "types.story.transitions[0].colour"], ignoreOrder: true);
    }

    // TP-57
    [Theory]
    [InlineData("child", "{parent: task, child: finding}", "{parent: task, child: [finding]}")]
    [InlineData("to", "{parent: story, to: done, child: task,", "{parent: story, to: [done], child: task,")]
    [InlineData("gate child", "{parent: story, to: done, child: task,", "{parent: story, to: done, child: [task],")]
    [InlineData("all-in", "all-in: backlog, min: 1}", "all-in: [backlog], min: 1}")]
    [InlineData("parent-states", "parent-states: in-progress,", "parent-states: [in-progress],")]
    [InlineData("roles", "{from: backlog, to: in-review, trigger: submitted, roles: dev}", "{from: backlog, to: in-review, trigger: submitted, roles: [dev]}")]
    [InlineData("from", "{from: backlog, to: in-review, trigger: submitted, roles: dev}", "{from: [backlog], to: in-review, trigger: submitted, roles: dev}")]
    [InlineData("states", "{child: task, states: {class: satisfies-dependencies}", "{child: task, states: [done]")]
    public void Scalar_and_one_element_list_load_identically(string field, string scalar, string list)
    {
        var baseline = SampleText;
        if (field == "states")
        {
            // Advance states have no scalar in the sample; compare scalar and list against each other.
            baseline = Mutate(SampleText, scalar, "{child: task, states: done");
            scalar = "{child: task, states: done";
        }

        Describe(Loaded(Parse(Mutate(baseline, scalar, list))).Definition)
            .ShouldBe(Describe(Loaded(Parse(baseline)).Definition));
    }

    // TP-57
    [Fact]
    public void Class_form_parses_to_a_class_selector()
    {
        Definition.Gates[0].Selector.ShouldBe(new StateSelector.Class(StateClass.SatisfiesDependencies));
        Definition.Gates[4].Selector.ShouldBe(new StateSelector.States([new("backlog")]));
    }

    // TP-57, TP-260
    [Theory]
    [InlineData("all-in: {class: terminal}}\n    - {parent: story, to: [obsolete", "all-in: {class: finished}}\n    - {parent: story, to: [obsolete", "rollups.gates[1].all-in.class")]
    [InlineData("{name: obsolete, kind: terminal}\n      - {name: cancelled", "{name: obsolete, kind: final}\n      - {name: cancelled", "types.story.states[7].kind")]
    [InlineData("{parent: story, to: done, child: task, all-in:", "{parent: story, to: done, child: task, some-in:", "rollups.gates[0].some-in")]
    [InlineData("review: {feedback: activity-records}", "review: {feedback: records}", "types.task.stages[1].review.feedback")]
    public void Unknown_closed_value_fails_load_naming_the_yaml_path(string from, string to, string path) =>
        Failures(Parse(Mutate(SampleText, from, to))).ShouldContain(v => v.Code == ViolationCode.SchemaInvalid && v.Target == path);

    // TP-260: known values parse to the closed Domain instances.
    [Fact]
    public void Known_closed_values_parse()
    {
        var story = TypeOf("story");
        story.StateOf(new("done"))!.Kind.ShouldBe(StateKind.Terminal);
        story.StateOf(new("awaiting-human"))!.Kind.ShouldBe(StateKind.Park);
        story.StateOf(new("backlog"))!.Kind.ShouldBe(StateKind.Normal);
        Definition.Gates.Select(g => g.Quantifier).ShouldAllBe(q => q == Quantifier.AllIn);
    }

    [Fact]
    public void Feedback_child_items_may_name_its_finding_type()
    {
        var yaml = Mutate(SampleText, "review: {feedback: child-items}", "review: {feedback: {child-items: finding}}");

        Loaded(Parse(yaml)).Definition.TypeOf(new("code-review")).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value
            .StageAt(new("pending"))!.Review!.Feedback.ShouldBe(new FeedbackMode.ChildItems(new("finding")));
    }

    [Fact]
    public void Stage_lease_is_iso_8601_and_defaults_from_options()
    {
        TypeOf("story").Stages.ShouldAllBe(s => s.LeaseDuration == TimeSpan.FromHours(1));

        var yaml = Mutate(Minimal, "{state: open, role: dev}", "{state: open, role: dev, lease: PT45M}");
        var stage = Loaded(Parse(yaml)).Definition.Types[0].Stages.ShouldHaveSingleItem();

        stage.LeaseDuration.ShouldBe(TimeSpan.FromMinutes(45));
    }

    // The schema's closed sets are the Domain's; drift would let a value pass one and fail the other.
    [Fact]
    public void Schema_enums_match_domain_closed_values()
    {
        var defs = JsonNode.Parse(File.ReadAllText(SchemaPath))!["$defs"]!;

        Enum(defs["state-kind"]!).ShouldBe(Closed<StateKind>(), ignoreOrder: true);
        Enum(defs["state-class"]!).ShouldBe(Closed<StateClass>(), ignoreOrder: true);
        Enum(defs["feedback-mode"]!).ShouldBe([FeedbackModes.ChildItems, FeedbackModes.ActivityRecords], ignoreOrder: true);
        defs["gate"]!["properties"]!.AsObject().Select(p => p.Key).Intersect(Closed<Quantifier>())
            .ShouldBe(Closed<Quantifier>(), ignoreOrder: true);
    }

    private static IEnumerable<string> Enum(JsonNode node) => node["enum"]!.AsArray().Select(v => v!.GetValue<string>());

    private static IEnumerable<string> Closed<T>() where T : NonBlankString =>
        typeof(T).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(T))
            .Select(f => ((T)f.GetValue(null)!).Value);

    // Structural fingerprint; records holding lists compare by reference, so compare their contents.
    private static string Describe(WorkflowDefinition def) => string.Join("\n",
    [
        .. def.ChildRules.Select(r => $"child {r.Parent}>{r.Child}"),
        .. def.Gates.Select(g => $"gate {g.ParentType}>{string.Join(",", g.To)} [{string.Join(",", g.ChildTypes)}] {g.Quantifier} {Describe(g.Selector)} {g.Min}"),
        .. def.Advances.Select(a => $"advance {a.ChildType} {Describe(a.Selector)} {a.ParentType} {a.Trigger}"),
        .. def.Types.SelectMany(t => t.Transitions.Select(x => $"{t.Name} {x.From}>{x.Target} {x.Trigger} [{string.Join(",", x.Roles)}]")),
        .. def.Types.SelectMany(t => t.Stages.Select(s => $"{t.Name} stage {s.State} [{string.Join(",", s.ParentStates)}]")),
    ]);

    private static string Describe(StateSelector selector) => selector switch
    {
        StateSelector.Class c => $"class:{c.Of}",
        StateSelector.States s => $"states:{string.Join(",", s.Names)}",
        _ => throw new InvalidOperationException(),
    };
}
