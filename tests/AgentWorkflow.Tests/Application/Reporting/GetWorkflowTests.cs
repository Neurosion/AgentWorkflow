using System.Text.Json;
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
            backlog --> done : submitted-light (dev)
            backlog --> obsolete : obsoleted (human, system)
            in_review --> awaiting_decision : ask (code-reviewer)
            in_review --> done : approved (code-reviewer)
            in_review --> awaiting_decision : escalated (code-reviewer)
            in_review --> backlog : changes-requested (code-reviewer)
            in_review --> obsolete : obsoleted (human, system)
            awaiting_decision --> backlog : resume (system)
            awaiting_decision --> in_review : resume (system)
            awaiting_decision --> obsolete : obsoleted (human, system)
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
        var story = Full("story").Types.ShouldHaveSingleItem();

        story.Initial.ShouldBe("backlog");
        story.States.Single(s => s.Name == "done").Classes.ShouldBe(["terminal", "satisfies-dependencies"]);
        var architected = story.Transitions.Single(t => t.Trigger == "architected");
        architected.Guards.Select(g => g.Name).ShouldBe(["sections-present", "output-schema"]);
        story.Transitions.Single(t => t.Trigger == "resume").ReturnToOrigin.ShouldBeTrue();
        architected.Output.Children.ShouldBe(["task", "code-review", "security-review"]);
        var claim = story.Claims.Single(c => c.State == "defined");
        (claim.To, claim.Lease).ShouldBe(("defined", "01:00:00"));
        claim.Roles.ShouldBe(["architect"]);
        claim.Projection.ShouldBe(["Brief", "Description", "Use Cases", "Acceptance Criteria"]);
        story.Gates.ShouldContain(g => g.To.Contains("done") && g.Children.Contains("task") && g.States.States != null && g.States.States.SequenceEqual(new[] { "done", "obsolete" }));
        story.Advances.Select(a => a.Trigger).ShouldBe(["tasks-complete", "resume"]);
        story.Derived.Select(d => d.Name).ShouldContain("reviewed");
        story.Children.ShouldContain("flag");
    }

    [Fact]
    public void Task_transition_when_is_described() =>
        Full("task").Types[0].Transitions.Single(t => t.Trigger == "approved").When
            .ShouldBe(new WhenView("outcome", "clean"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unknown_type_is_not_found_for_json(bool full) =>
        Code(_sut.RunJson("epic", full)).ShouldBe(ViolationCode.NotFound);

    [Fact]
    public void Outline_lists_every_type_with_shape_and_points_to_the_detail_sources()
    {
        var outline = Outline(null);

        outline.Types.Select(t => t.Name).ShouldBe(Definition.Types.Select(t => t.Name.Value));
        outline.Detail.ShouldContain("workflow_state");
        outline.Detail.ShouldContain("full=true");
    }

    [Fact]
    public void Outline_describes_states_claims_and_transitions_without_the_full_only_rules()
    {
        var story = Outline("story").Types.ShouldHaveSingleItem();

        story.Initial.ShouldBe("backlog");
        story.States.Single(s => s.Name == "done").Kind.ShouldNotBeNullOrEmpty();
        var claim = story.Claims.Single(c => c.State == "defined");
        claim.Roles.ShouldBe(["architect"]);
        claim.Projection.ShouldBe(["Brief", "Description", "Use Cases", "Acceptance Criteria"]);
        var architected = story.Transitions.Single(t => t.Trigger == "architected");
        architected.Roles.ShouldBe(["architect"]);
        architected.Output["children"].ShouldBe(["task", "code-review", "security-review"]);
        architected.Output.Keys.ShouldNotContain("activities");
        story.Transitions.Single(t => t.Trigger == "resume").ReturnToOrigin.ShouldBe(true);
        architected.ReturnToOrigin.ShouldBeNull();
        Outline("task").Types[0].Transitions.Single(t => t.Trigger == "approved").When.ShouldBe(new WhenView("outcome", "clean"));
                var shape = typeof(TypeOutlineView).GetProperties().Select(p => p.Name).ToList();
        shape.ShouldNotContain("Gates");
        shape.ShouldNotContain("Advances");
        shape.ShouldNotContain("Derived");
    }

    [Fact]
    public void Param_matrix_selects_outline_or_full_and_all_or_one_type()
    {
        Ok(_sut.RunJson(null, false)).ShouldBeOfType<WorkflowOutlineView>().Types.Count.ShouldBe(Definition.Types.Count);
        Ok(_sut.RunJson("task", false)).ShouldBeOfType<WorkflowOutlineView>().Types.ShouldHaveSingleItem().Name.ShouldBe("task");
        Ok(_sut.RunJson(null, true)).ShouldBeOfType<WorkflowView>().Types.Count.ShouldBe(Definition.Types.Count);
        Ok(_sut.RunJson("task", true)).ShouldBeOfType<WorkflowView>().Types.ShouldHaveSingleItem().Name.ShouldBe("task");
    }

    [Fact]
    public void Outline_is_deterministic() =>
        JsonSerializer.Serialize(Ok(_sut.RunJson(null, false))).ShouldBe(JsonSerializer.Serialize(Ok(new GetWorkflow(Sample()).RunJson(null, false))));

    [Fact]
    public void Unknown_type_is_not_found_for_mermaid() =>
        Code(_sut.RunMermaid("epic")).ShouldBe(ViolationCode.NotFound);

    private WorkflowView Full(string? type) => Ok(_sut.RunJson(type, true)).ShouldBeOfType<WorkflowView>();

    private WorkflowOutlineView Outline(string? type) => Ok(_sut.RunJson(type, false)).ShouldBeOfType<WorkflowOutlineView>();

    private static T Ok<T>(Outcome<T> outcome) =>
        outcome.ShouldBeOfType<Outcome<T>.Ok>().Value;

    private static ViolationCode Code<T>(Outcome<T> outcome) =>
        outcome.ShouldBeOfType<Outcome<T>.Failed>().Violations.ShouldHaveSingleItem().Code;
}
