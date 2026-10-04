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
        Item("S1-R1", "finding", "open", parent: "S1", sections: [("Plan", "p")]),
        Item("S2", state: "defined", sections: StorySections),
        Item("S3", state: "in-progress", sections: [("Technical Direction", "")]),
        Item("S3-T1", "task", parent: "S3", sections: []),
        Item("S4", state: "in-progress", sections: [("Technical Direction", new string('x', 20_000)), ("Test Plan", "tp")]),
        Item("S4-T1", "task", parent: "S4", sections: []),
        Item("LONE-T1", "task", sections: []));

    private async Task<Outcome<ContextView>> Run(string item, string stage, string? section = null, bool parent = false) =>
        await new GetContext(_reader, Sample()).RunAsync(item, stage, section, parent, Ct);

    private async Task<Violation> Refused(string item, string stage, string? section, bool parent) =>
        (await Run(item, stage, section, parent)).ShouldBeOfType<Outcome<ContextView>.Failed>().Violations.ShouldHaveSingleItem();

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
        parent.Index.ShouldBe([new SectionIndexEntry("Technical Direction", 2), new SectionIndexEntry("Test Plan", 2)]);
        view.Section.ShouldBeNull();
    }

    [Fact]
    public async Task Declared_parent_section_is_fetched_in_full()
    {
        var view = (await Run("S1-T1", "backlog", "Technical Direction", parent: true)).ShouldBeOfType<Outcome<ContextView>.Ok>().Value;

        view.Section.ShouldBe(new SectionView("Technical Direction", "td"));
        view.Parent.ShouldBeNull();
        view.Sections.ShouldBeEmpty();
    }

    [Fact]
    public async Task Large_parent_section_is_indexed_by_size_and_fetched_untruncated()
    {
        var index = (await Run("S4-T1", "backlog")).ShouldBeOfType<Outcome<ContextView>.Ok>().Value.Parent.ShouldNotBeNull().Index;
        index[0].ShouldBe(new SectionIndexEntry("Technical Direction", 20_000));

        var fetched = (await Run("S4-T1", "backlog", "Technical Direction", parent: true)).ShouldBeOfType<Outcome<ContextView>.Ok>().Value;
        fetched.Section.ShouldNotBeNull().Text.Length.ShouldBe(20_000);
    }

    [Fact]
    public async Task Empty_parent_section_is_indexed_with_zero_chars()
    {
        var index = (await Run("S3-T1", "backlog")).ShouldBeOfType<Outcome<ContextView>.Ok>().Value.Parent.ShouldNotBeNull().Index;

        index.ShouldContain(new SectionIndexEntry("Technical Direction", 0));
    }

    [Theory]
    [InlineData("Scratch", true)]
    [InlineData("Acceptance Criteria", true)]
    [InlineData("Technical Directio", true)]
    [InlineData("technical direction", true)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("Technical Direction", false)]
    public async Task Undeclared_misspelled_blank_or_parentless_fetch_is_refused(string section, bool parent)
    {
        var violation = await Refused("S1-T1", "backlog", section, parent);

        violation.Code.ShouldBe(ViolationCode.SectionNotReadable);
    }

    [Fact]
    public async Task Declared_section_the_parent_lacks_is_not_readable()
    {
        (await Refused("S3-T1", "backlog", "Test Plan", parent: true)).Code.ShouldBe(ViolationCode.SectionNotReadable);
    }

    [Fact]
    public async Task Stage_without_parent_declaration_cannot_fetch_parent_text()
    {
        (await Refused("S1-R1", "open", "Plan", parent: true)).Code.ShouldBe(ViolationCode.SectionNotReadable);
    }

    [Fact]
    public async Task Parentless_item_has_no_parent_view_and_cannot_fetch()
    {
        var view = (await Run("LONE-T1", "backlog")).ShouldBeOfType<Outcome<ContextView>.Ok>().Value;

        view.Parent.ShouldBeNull();
        (await Refused("LONE-T1", "backlog", "Technical Direction", parent: true)).Code.ShouldBe(ViolationCode.SectionNotReadable);
    }

    [Fact]
    public void Section_not_readable_is_a_well_known_code()
    {
        ViolationCode.SectionNotReadable.Value.ShouldBe("section-not-readable");
        ViolationCode.WellKnown.ShouldContain(ViolationCode.SectionNotReadable);
    }

    [Fact]
    public async Task Fetch_of_unknown_item_or_stage_is_not_found()
    {
        (await Refused("NOPE", "backlog", "Technical Direction", parent: true)).Code.ShouldBe(ViolationCode.NotFound);
        (await Refused("S1-T1", "done", "Technical Direction", parent: true)).Code.ShouldBe(ViolationCode.NotFound);
    }

    [Fact]
    public async Task No_parent_sections_without_a_declaration()
    {
        var view = (await Run("S1-R1", "open")).ShouldBeOfType<Outcome<ContextView>.Ok>().Value;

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
