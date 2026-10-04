using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

public class EffectLoadingTests
{
    private const string MinimalFinish = "finish: {roles: dev, to: done}";
    private const string PriorityPath = "types.story.states.open.actions.finish.effects[0].set.priority";

    // Re-review `all` (F-55 as an F-56 effect): a reopened review sends every passed sibling review back to pending.
    public static string ReReviewAll { get; } = Mutate(
        Mutate(
            SampleText,
            "          findings-resolved: {roles: system, to: pending}",
            "          findings-resolved:\n"
            + "            roles: system\n"
            + "            to: pending\n"
            + "            effects: [{target: siblings, types: [code-review, security-review], states: {class: satisfies-dependencies}, set: {status: pending}}]"),
        "      passed: {kind: terminal, satisfies-dependencies: true}",
        "      passed:\n        kind: terminal\n        satisfies-dependencies: true\n        actions:\n          rereview: {roles: system, to: pending}");

    private static string SelfPriority(string rule) =>
        Mutate(Minimal, MinimalFinish, $"finish: {{roles: dev, to: done, effects: [{{target: self, set: {{priority: {rule}}}}}]}}");

    private static IValueExpression Expression(string rule) =>
        Loaded(Parse(SelfPriority(rule))).Definition.TypeOf(new ItemTypeName("story"))
            .ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value
            .Transitions.First(t => t.Trigger.Value == "finish").Effects.ShouldHaveSingleItem().Set[ItemField.Priority];

    [Fact]
    public void Sample_declares_effects_only_on_the_abandon_triggers_and_only_to_terminate_children() =>
        Definition.Types.SelectMany(t => t.Transitions).Where(t => t.Effects.Count > 0).ShouldSatisfyAllConditions(
            transitions => transitions.ShouldNotBeEmpty(),
            transitions => transitions.ShouldAllBe(t => t.Trigger.Value == "obsoleted" || t.Trigger.Value == "cancelled"),
            transitions => transitions.SelectMany(t => t.Effects).ShouldAllBe(e =>
                e.Target.Value == "children" && e.Set.Keys.SequenceEqual(new[] { ItemField.Status })));

    [Fact]
    public void Re_review_all_fixture_loads_its_effect()
    {
        var effect = Loaded(Parse(ReReviewAll)).Definition.TypeOf(new ItemTypeName("code-review"))
            .ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value
            .Transitions.Single(t => t.Trigger.Value == "findings-resolved").Effects.ShouldHaveSingleItem();

        effect.Target.ShouldBe(EffectTarget.Siblings);
        effect.Types.Select(t => t.Value).ShouldBe(["code-review", "security-review"]);
        effect.States.ShouldBe(new StateSelector.Class(StateClass.SatisfiesDependencies));
        effect.Set[ItemField.Status].ShouldBeOfType<LiteralExpression>().Value!.GetValue<string>().ShouldBe("pending");
    }

    private static string Finish(string effect) =>
        Mutate(Minimal, MinimalFinish, $"finish: {{roles: dev, to: done, effects: [{effect}]}}");

    private static EffectDefinition LoadedEffect(string effect) =>
        Loaded(Parse(Finish(effect))).Definition.TypeOf(new ItemTypeName("story")).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value
            .Transitions.First(t => t.Trigger.Value == "finish").Effects.ShouldHaveSingleItem();

    [Fact]
    public void A_record_effect_on_a_related_target_loads_its_relation_and_payload()
    {
        var effect = LoadedEffect("{target: related, relation: affects, record: {kind: decision.answered, outcome: answered, note: done}}");

        effect.Target.ShouldBe(EffectTarget.Related);
        effect.Relation.ShouldBe(new RelationKind("affects"));
        effect.Record.ShouldBe(new RecordPayload(new ActivityKind("decision.answered"), new ActivityOutcome("answered"), "done"));
        effect.Set.ShouldBeEmpty();
    }

    [Fact]
    public void A_record_effect_may_target_self_with_no_note()
    {
        LoadedEffect("{target: self, record: {kind: build, outcome: clean}}").Record.ShouldBe(new RecordPayload(new ActivityKind("build"), new ActivityOutcome("clean")));
    }

    [Theory]
    [InlineData("{target: related, record: {kind: build, outcome: clean}}", "relation")]
    [InlineData("{target: parent, relation: affects, record: {kind: build, outcome: clean}}", "relation")]
    public void The_relation_goes_with_the_related_target_and_only_there(string effect, string fragment) =>
        Failures(Parse(Finish(effect))).ShouldContain(v => v.Message.Contains(fragment));

    [Fact]
    public void An_effect_with_neither_set_nor_record_fails_to_load() =>
        Failures(Parse(Finish("{target: parent}"))).ShouldNotBeEmpty();

    [Fact]
    public void Re_review_all_sends_passed_sibling_reviews_back_to_pending()
    {
        var def = Loaded(Parse(ReReviewAll)).Definition;
        var story = new WorkItem(new WorkItemId("S-1"), new ItemTypeName("story"), "s", new StateName("in-review"));
        WorkItem Child(string id, string type, string state) => new(new WorkItemId(id), new ItemTypeName(type), id, new StateName(state), parent: story.Id);
        var reopened = Child("S-1-CR1", "code-review", "pending");
        var passed = Child("S-1-SR1", "security-review", "passed");
        var task = Child("S-1-T1", "task", "done");
        var fired = def.TypeOf(reopened.Type).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value
            .Transitions.Single(t => t.Trigger.Value == "findings-resolved");

        var targets = new EffectPlanner(new WorkflowPolicy(Sample.Guards))
            .Plan(def, fired, new EffectScope(reopened, story, [], [passed, task], StageOutput.Empty), new ActorId("rollup"), new OperationId("op-1"), DateTimeOffset.UnixEpoch)
            .ShouldBeOfType<Outcome<IReadOnlyList<WorkItem>>.Ok>().Value;

        targets.ShouldBe([passed]);
        passed.State.Value.ShouldBe("pending");
        passed.Transitions.ShouldHaveSingleItem().Cause.ShouldBe(reopened.Id);
        task.PendingChanges.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"var": "item.status"}""", """{"item": {"status": "done"}}""", "\"done\"")]
    [InlineData("""{"if": [{"==": [{"var": "output.outcome"}, "clean"]}, "dev", null]}""", """{"output": {"outcome": "clean"}}""", "\"dev\"")]
    [InlineData("""{"if": [{"==": [{"var": "output.outcome"}, "clean"]}, "dev", null]}""", """{"output": {"outcome": "findings"}}""", "null")]
    [InlineData("""{"and": [true, {"<": [1, 2]}]}""", "{}", "true")]
    [InlineData("""{"or": [false, {">=": [{"var": "target.priority"}, 3]}]}""", """{"target": {"priority": 5}}""", "true")]
    [InlineData("""{"!==": [1, "1"]}""", "{}", "true")]
    [InlineData("5", "{}", "5")]
    public void Expression_evaluates_the_allowed_operators(string rule, string data, string expected)
    {
        var result = Expression(rule).Evaluate(JsonNode.Parse(data)!.AsObject()).ShouldBeOfType<Outcome<JsonNode?>.Ok>().Value;

        JsonNode.DeepEquals(result, JsonNode.Parse(expected)).ShouldBeTrue(result?.ToJsonString());
    }

    [Theory]
    [InlineData("""{"cat": ["a", "b"]}""", "cat")]
    [InlineData("""{"var": "secrets.token"}""", "secrets")]
    [InlineData("""{"var": 3}""", "var")]
    [InlineData("""{"==": [1, 1], "var": "item.id"}""", "exactly one")]
    [InlineData("""[1, {"map": []}]""", "map")]
    public void Expression_outside_the_allowlist_fails_load_at_its_path(string rule, string fragment) =>
        Failures(Parse(SelfPriority(rule))).ShouldContain(v => v.Target == PriorityPath && v.Message.Contains(fragment));

    [Fact]
    public void Allowlist_comes_from_options()
    {
        var outcome = Reader(operators: ["var"]).Parse(SelfPriority("""{"if": [true, 1, 2]}"""), SampleDir);

        Failures(outcome).ShouldContain(v => v.Target == PriorityPath && v.Message.Contains("if"));
    }

    [Fact]
    public void Unknown_effect_target_fails_the_schema() =>
        Failures(Parse(Mutate(SelfPriority("1"), "target: self", "target: cousins")))
            .ShouldContain(v => v.Code == ViolationCode.SchemaInvalid);

    [Fact]
    public void Operators_the_adapter_does_not_support_are_invalid_options() =>
        new WorkflowOptionsValidator().Validate(null, new WorkflowOptions { ExpressionOperators = ["var", "cat"] })
            .Failures.ShouldHaveSingleItem().ShouldContain("cat");
}
