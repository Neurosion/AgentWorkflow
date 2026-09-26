using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Persistence;

public class SectionMatchesTests
{
    private static readonly WorkItem Item = new(
        new WorkItemId("X-1"),
        new ItemTypeName("story"),
        "t",
        new StateName("backlog"),
        sections: [new(new SectionName("Test Plan"), "- [ ] TP-45 evaluate")]);

    public static SectionMatches Valid(string section, string pattern) =>
        SectionMatches.Create(new SectionName(section), pattern).ShouldBeOfType<Outcome<SectionMatches>.Ok>().Value;

    [Theory]
    [InlineData("Test Plan", "TP-\\d+", true)]
    [InlineData("Test Plan", "TP-99", false)]
    [InlineData("Flags", ".*", false)]
    public void Matches_pattern_in_section(string section, string pattern, bool expected) =>
        Valid(section, pattern).IsSatisfiedBy(Item).ShouldBe(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("(")]
    [InlineData("(a)\\1")]
    [InlineData("TP(?=-)")]
    [InlineData("(?<=- )TP")]
    [InlineData("(?>TP)")]
    public void Invalid_or_backtracking_only_pattern_is_rejected(string? pattern) =>
        SectionMatches.Create(new SectionName("Test Plan"), pattern)
            .ShouldBeOfType<Outcome<SectionMatches>.Failed>()
            .Violations.ShouldHaveSingleItem()
            .Code.ShouldBe(ViolationCode.Rejected);

    // Catastrophic-backtracking shape; must stay linear rather than time out.
    [Fact]
    public void Nested_quantifier_pattern_evaluates_without_timeout()
    {
        var item = new WorkItem(
            new WorkItemId("X-2"),
            new ItemTypeName("story"),
            "t",
            new StateName("backlog"),
            sections: [new(new SectionName("Notes"), new string('a', 50_000) + "!")]);

        Valid("Notes", "^(a+)+$").IsSatisfiedBy(item).ShouldBeFalse();
    }
}
