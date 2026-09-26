using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Tests.Application.Context;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Reading;

// TP-81
public class GetContextTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static readonly (string, string)[] StorySections =
    [
        ("Description", "d"), ("Use Cases", "u"), ("Acceptance Criteria", "a"), ("Technical Direction", "td"), ("Test Plan", "tp"), ("Notes", "n"),
    ];

    private readonly InMemoryReader _reader = new InMemoryReader().Add(
        Item("S1", state: "in-progress", sections: StorySections),
        Item("S1-T1", "task", parent: "S1", sections: [("Plan", "p"), ("Scratch", "s")]),
        Item("S1-R1", "finding", "fixed", parent: "S1", sections: [("Plan", "p")]),
        Item("S2", state: "defined", sections: StorySections));

    private async Task<Outcome<ContextView>> Run(string item, string stage) =>
        await new GetContext(_reader, Sample()).RunAsync(item, stage, Ct);

    [Fact]
    public async Task Stage_gets_exactly_its_projection_in_declared_order()
    {
        var view = (await Run("S2", "architected")).ShouldBeOfType<Outcome<ContextView>.Ok>().Value;

        view.Sections.Keys.ShouldBe(["Use Cases", "Acceptance Criteria", "Technical Direction"]);
        view.Type.ShouldBe("story");
        view.Stage.ShouldBe("architected");
        view.Parent.ShouldBeNull();
    }

    [Fact]
    public async Task Child_stage_gets_exactly_the_declared_parent_projection()
    {
        var view = (await Run("S1-T1", "backlog")).ShouldBeOfType<Outcome<ContextView>.Ok>().Value;

        view.Sections.ShouldBeEmpty();
        var parent = view.Parent.ShouldNotBeNull();
        parent.Id.ShouldBe("S1");
        parent.Sections.ShouldBe(new Dictionary<string, string> { ["Technical Direction"] = "td", ["Test Plan"] = "tp" });
    }

    [Fact]
    public async Task No_parent_sections_without_a_declaration()
    {
        var view = (await Run("S1-R1", "fixed")).ShouldBeOfType<Outcome<ContextView>.Ok>().Value;

        view.Parent.ShouldBeNull();
        _reader.Gets.ShouldNotContain(new WorkItemId("S1"));
    }

    [Theory]
    [InlineData("NOPE", "backlog", "NOPE")]
    [InlineData("S1-T1", "done", "done")]
    [InlineData("S1-T1", "architected", "architected")]
    public async Task Unknown_item_or_stage_is_not_found(string item, string stage, string target)
    {
        var violation = (await Run(item, stage)).ShouldBeOfType<Outcome<ContextView>.Failed>().Violations.ShouldHaveSingleItem();

        violation.Code.ShouldBe(ViolationCode.NotFound);
        violation.Target.ShouldBe(target);
    }

    [Fact]
    public async Task Blank_item_and_stage_are_both_rejected() =>
        (await Run(" ", "")).ShouldBeOfType<Outcome<ContextView>.Failed>().Violations.Count.ShouldBe(2);
}
