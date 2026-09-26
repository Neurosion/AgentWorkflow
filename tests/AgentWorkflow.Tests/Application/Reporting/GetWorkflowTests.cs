using AgentWorkflow.Application.Reporting;
using AgentWorkflow.Domain.Primitives;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Reporting;

public class GetWorkflowTests
{
    private const string TaskDiagram = """
        stateDiagram-v2
            state "in-review" as in_review
            state "awaiting-human" as awaiting_human
            [*] --> backlog
            backlog --> in_review : submitted (dev)
            in_review --> done : approved (code-reviewer)
            in_review --> backlog : changes-requested (code-reviewer)
            backlog --> obsolete : obsoleted (business-analyst, architect, qa, dev, code-reviewer, security-reviewer, human)
            in_review --> obsolete : obsoleted (business-analyst, architect, qa, dev, code-reviewer, security-reviewer, human)
            awaiting_human --> backlog : answer (human)
            awaiting_human --> in_review : answer (human)
            backlog --> awaiting_human : ask (dev)
            in_review --> awaiting_human : ask (code-reviewer)
            done --> [*]
            obsolete --> [*]
            note right of awaiting_human : park

        """;

    private readonly GetWorkflow _sut = new(Sample());

    [Fact]
    public void Mermaid_for_task_matches_the_golden_diagram()
    {
        var view = Ok<WorkflowDiagramsView>(_sut.Run("task", "mermaid"));

        view.Diagrams.ShouldHaveSingleItem().Mermaid.ShouldBe(TaskDiagram.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Mermaid_without_type_renders_one_diagram_per_type_in_definition_order() =>
        Ok<WorkflowDiagramsView>(_sut.Run(null, "mermaid")).Diagrams.Select(d => d.Type)
            .ShouldBe(Definition.Types.Select(t => t.Name.Value));

    [Fact]
    public void Json_is_the_default_and_describes_states_transitions_stages_and_rules()
    {
        var story = Ok<WorkflowView>(_sut.Run("story", null)).Types.ShouldHaveSingleItem();

        story.Initial.ShouldBe("backlog");
        story.States.Single(s => s.Name == "done").Classes.ShouldBe(["terminal", "satisfies-dependencies"]);
        story.States.Single(s => s.Name == "awaiting-human").Kind.ShouldBe("park");
        var architected = story.Transitions.Single(t => t.Trigger == "architected");
        architected.Guards.Select(g => g.Name).ShouldBe(["sections-present", "output-schema"]);
        story.Transitions.Single(t => t.Trigger == "answer").ReturnToOrigin.ShouldBeTrue();
        story.Stages.Single(s => s.State == "defined").Output.Children.ShouldBe(["task", "code-review", "security-review"]);
        story.Gates.ShouldContain(g => g.To.Contains("done") && g.Children.Contains("task") && g.States.Class == "satisfies-dependencies");
        story.Advances.ShouldHaveSingleItem().Trigger.ShouldBe("tasks-complete");
        story.Derived.Select(d => d.Name).ShouldContain("reviewed");
        story.Children.ShouldContain("flag");
    }

    [Fact]
    public void Task_transition_when_is_described() =>
        Ok<WorkflowView>(_sut.Run("task", "json")).Types[0].Transitions.Single(t => t.Trigger == "approved").When
            .ShouldBe(new WhenView("outcome", "clean"));

    [Fact]
    public void Unknown_type_is_not_found() =>
        Code(_sut.Run("epic", null)).ShouldBe(ViolationCode.NotFound);

    [Fact]
    public void Unknown_format_is_rejected() =>
        Code(_sut.Run(null, "svg")).ShouldBe(ViolationCode.Rejected);

    private static T Ok<T>(Outcome<object> outcome) =>
        outcome.ShouldBeOfType<Outcome<object>.Ok>().Value.ShouldBeOfType<T>();

    private static ViolationCode Code(Outcome<object> outcome) =>
        outcome.ShouldBeOfType<Outcome<object>.Failed>().Violations.ShouldHaveSingleItem().Code;
}
