using AgentWorkflow.Domain.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Workflows;

public class QuantifierTests
{
    private static readonly (string Child, bool In)[] Mixed = [("a", true), ("b", false)];

    private static Quantifier Of(string value) =>
        new[] { Quantifier.AllIn, Quantifier.AnyIn, Quantifier.NoneIn }.Single(q => q.Value == value);

    [Theory]
    [InlineData("all-in", new[] { true, true }, true)]
    [InlineData("all-in", new[] { true, false }, false)]
    [InlineData("any-in", new[] { false, true }, true)]
    [InlineData("any-in", new bool[0], false)]
    [InlineData("none-in", new[] { false, false }, true)]
    [InlineData("none-in", new[] { false, true }, false)]
    public void Holds_over_tested_children(string quantifier, bool[] tested, bool holds) =>
        Of(quantifier).Holds(tested).ShouldBe(holds);

    [Theory]
    [InlineData("all-in", new[] { "b" })]
    [InlineData("none-in", new[] { "a" })]
    [InlineData("any-in", new string[0])]
    public void Offenders_are_the_children_that_break_it(string quantifier, string[] offenders) =>
        Of(quantifier).Offenders(Mixed).ShouldBe(offenders);

    [Fact]
    public void Any_in_with_none_in_blames_every_child() =>
        Quantifier.AnyIn.Offenders([("a", false), ("b", false)]).ShouldBe(["a", "b"]);
}
