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
    [InlineData("  story:\n    initial: open", "  story:\n    bogus: 1\n    initial: open", "types.story.bogus", "unknown key")]
    [InlineData("  story:\n    initial: open\n", "  story:\n", "types.story", "initial")]
    [InlineData("id: mini", "id: [mini]", "id", "string")]
    [InlineData("done: {kind: terminal, satisfies-dependencies: true}", "done: {kind: terminal, satisfies-dependencies: maybe}", "types.story.states.done.satisfies-dependencies", "boolean")]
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
        var yaml = Mutate(Mutate(Minimal, "id: mini", "id: [mini]"), "finish: {roles: dev, to: done}", "finish: {roles: dev, to: done, colour: red}");

        Failures(Parse(yaml)).Select(v => v.Target).ShouldBe(["id", "types.story.states.open.actions.finish.colour"], ignoreOrder: true);
    }

    // TP-57
    [Theory]
    [InlineData("child", "{parent: finding, child: decision}", "{parent: finding, child: [decision]}")]
    [InlineData("to", "{parent: story, to: done, child: task,", "{parent: story, to: [done], child: task,")]
    [InlineData("gate child", "{parent: story, to: done, child: task,", "{parent: story, to: done, child: [task],")]
    [InlineData("all-in", "child: task, all-in: [done, obsolete]}", "child: task, all-in: [done]}")]
    [InlineData("parent-in", "guards: {parent-in: in-progress}", "guards: {parent-in: [in-progress]}")]
    [InlineData("roles", "ask: {roles: dev}", "ask: {roles: [dev]}")]
    [InlineData("states", "{child: task, states: [done, obsolete]", "{child: task, states: [done]")]
    public void Scalar_and_one_element_list_load_identically(string field, string scalar, string list)
    {
        var baseline = SampleText;
        // The sample's selectors are two-element lists; compare a scalar and a one-element list against each other.
        if (field is "states" or "all-in")
        {
            var single = field == "states" ? "{child: task, states: done" : "child: task, all-in: done}";
            baseline = Mutate(SampleText, scalar, single);
            scalar = single;
        }

        Describe(Loaded(Parse(Mutate(baseline, scalar, list))).Definition)
            .ShouldBe(Describe(Loaded(Parse(baseline)).Definition));
    }

    // TP-57
    [Fact]
    public void Class_form_parses_to_a_class_selector()
    {
        Definition.Gates[1].Selector.ShouldBe(new StateSelector.Class(StateClass.Terminal));
        Definition.Gates[0].Selector.ShouldBe(new StateSelector.States([new("done"), new("obsolete")]));
        Definition.Gates[5].Selector.ShouldBe(new StateSelector.States([new("backlog"), new("obsolete")]));
    }

    // TP-57, TP-260
    [Theory]
    [InlineData("to: done, child: finding, all-in: {class: terminal}}", "to: done, child: finding, all-in: {class: finished}}", "rollups.gates[1].all-in.class")]
    [InlineData("obsolete: {kind: terminal}", "obsolete: {kind: final}", "types.story.states.obsolete.kind")]
    [InlineData("{parent: story, to: done, child: task, all-in:", "{parent: story, to: done, child: task, some-in:", "rollups.gates[0].some-in")]
    [InlineData("feedback: activity-records", "feedback: records", "types.task.states.in-review.output.feedback")]
    public void Unknown_closed_value_fails_load_naming_the_yaml_path(string from, string to, string path) =>
        Failures(Parse(Mutate(SampleText, from, to))).ShouldContain(v => v.Code == ViolationCode.SchemaInvalid && v.Target == path);

    // TP-260: known values parse to the closed Domain instances.
    [Fact]
    public void Known_closed_values_parse()
    {
        var story = TypeOf("story");
        story.StateOf(new("done"))!.Kind.ShouldBe(StateKind.Terminal);
        story.StateOf(new("awaiting-decision"))!.Kind.ShouldBe(StateKind.Normal);
        story.StateOf(new("backlog"))!.Kind.ShouldBe(StateKind.Normal);
        Definition.Gates.Select(g => g.Quantifier).ShouldAllBe(q => q == Quantifier.AllIn);
    }

    [Fact]
    public void Feedback_child_items_may_name_its_finding_type()
    {
        var yaml = Mutate(SampleText, "feedback: child-items", "feedback: {child-items: finding}");

        Loaded(Parse(yaml)).Definition.TypeOf(new("code-review")).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value
            .Transitions.Single(t => t.Trigger == new TriggerName("approved")).Review!.Feedback.ShouldBe(new FeedbackMode.ChildItems(new("finding")));
    }

    [Fact]
    public void Stage_lease_is_iso_8601_and_defaults_from_options()
    {
        TypeOf("story").Claims.ShouldAllBe(c => c.Lease!.Duration == TimeSpan.FromHours(1));

        var yaml = Mutate(Minimal, "claim: {roles: dev}", "claim: {roles: dev, lease: PT45M}");
        var claim = Loaded(Parse(yaml)).Definition.Types[0].Claims.ShouldHaveSingleItem();

        claim.Lease!.Duration.ShouldBe(TimeSpan.FromMinutes(45));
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
        .. def.Types.SelectMany(t => t.Claims.Select(c => $"{t.Name} claim {c.From} [{string.Join(",", c.Roles)}]")),
    ]);

    private static string Describe(StateSelector selector) => selector switch
    {
        StateSelector.Class c => $"class:{c.Of}",
        StateSelector.States s => $"states:{string.Join(",", s.Names)}",
        _ => throw new InvalidOperationException(),
    };
}
