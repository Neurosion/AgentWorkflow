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
            state "awaiting-decision" as awaiting_decision
            [*] --> backlog
            backlog --> awaiting_decision : ask (dev)
            backlog --> in_review : submitted (dev)
            backlog --> obsolete : obsoleted (business-analyst, architect, qa, dev, code-reviewer, security-reviewer, human)
            in_review --> awaiting_decision : ask (code-reviewer)
            in_review --> done : approved (code-reviewer)
            in_review --> backlog : changes-requested (code-reviewer)
            in_review --> obsolete : obsoleted (business-analyst, architect, qa, dev, code-reviewer, security-reviewer, human)
            awaiting_decision --> backlog : resume (system)
            awaiting_decision --> in_review : resume (system)
            awaiting_decision --> obsolete : obsoleted (business-analyst, architect, qa, dev, code-reviewer, security-reviewer, human)
            done --> [*]
            obsolete --> [*]

        """;

    private readonly GetWorkflow _sut = new(Sample());

    [Fact]
    public void Mermaid_for_task_matches_the_golden_diagram()
    {
        var view = Ok(_sut.RunMermaid("task"));

        view.Diagrams.ShouldHaveSingleItem().Mermaid.ShouldBe(TaskDiagram.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Mermaid_without_type_renders_one_diagram_per_type_in_definition_order() =>
        Ok(_sut.RunMermaid(null)).Diagrams.Select(d => d.Type)
            .ShouldBe(Definition.Types.Select(t => t.Name.Value));

    [Fact]
    public void Json_describes_states_transitions_claims_and_rules()
    {
        var story = Ok(_sut.RunJson("story")).Types.ShouldHaveSingleItem();

        story.Initial.ShouldBe("backlog");
        story.States.Single(s => s.Name == "done").Classes.ShouldBe(["terminal", "satisfies-dependencies"]);
        var architected = story.Transitions.Single(t => t.Trigger == "architected");
        architected.Guards.Select(g => g.Name).ShouldBe(["sections-present", "output-schema"]);
        story.Transitions.Single(t => t.Trigger == "resume").ReturnToOrigin.ShouldBeTrue();
        architected.Output.Children.ShouldBe(["task", "code-review", "security-review"]);
        var claim = story.Claims.Single(c => c.State == "defined");
        (claim.To, claim.Lease).ShouldBe(("defined", "01:00:00"));
        claim.Roles.ShouldBe(["architect"]);
        claim.Projection.ShouldBe(["Description", "Use Cases", "Acceptance Criteria"]);
        story.Gates.ShouldContain(g => g.To.Contains("done") && g.Children.Contains("task") && g.States.Class == "satisfies-dependencies");
        story.Advances.Select(a => a.Trigger).ShouldBe(["tasks-complete", "resume"]);
        story.Derived.Select(d => d.Name).ShouldContain("reviewed");
        story.Children.ShouldContain("flag");
    }

    [Fact]
    public void Task_transition_when_is_described() =>
        Ok(_sut.RunJson("task")).Types[0].Transitions.Single(t => t.Trigger == "approved").When
            .ShouldBe(new WhenView("outcome", "clean"));

    [Fact]
    public void Unknown_type_is_not_found_for_json() =>
        Code(_sut.RunJson("epic")).ShouldBe(ViolationCode.NotFound);

    [Fact]
    public void Unknown_type_is_not_found_for_mermaid() =>
        Code(_sut.RunMermaid("epic")).ShouldBe(ViolationCode.NotFound);

    private static T Ok<T>(Outcome<T> outcome) =>
        outcome.ShouldBeOfType<Outcome<T>.Ok>().Value;

    private static ViolationCode Code<T>(Outcome<T> outcome) =>
        outcome.ShouldBeOfType<Outcome<T>.Failed>().Violations.ShouldHaveSingleItem().Code;
}
