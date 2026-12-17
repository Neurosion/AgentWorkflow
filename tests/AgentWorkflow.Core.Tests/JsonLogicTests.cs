using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class JsonLogicTests
{
    private static Dictionary<string, object?> M(params (string, object?)[] e) => e.ToDictionary(x => x.Item1, x => x.Item2);

    private static readonly Dictionary<string, object?> Data = M(
        ("target", M(("priority", null), ("status", "open"), ("n", 3L))),
        ("list", new List<object?> { "a", "b" }));

    private static object? Eval(object? expr) => JsonLogic.Eval(expr, Data).Value;

    [Fact]
    public void Scalars_and_plain_maps_are_literals() =>
        ((Dictionary<string, object?>)Eval(M(("x", 1L), ("y", "z")))!)["y"].ShouldBe("z");

    [Fact]
    public void Var_reads_nested_paths_and_indexes()
    {
        Eval(M(("var", "target.status"))).ShouldBe("open");
        Eval(M(("var", "list.1"))).ShouldBe("b");
        Eval(M(("var", "target.nope.deeper"))).ShouldBeNull();
    }

    [Fact]
    public void If_picks_branch_and_supports_else_chains()
    {
        var isNull = M(("==", new List<object?> { M(("var", "target.priority")), null }));
        Eval(M(("if", new List<object?> { isNull, 2L, M(("var", "target.priority")) }))).ShouldBe(2L);
        Eval(M(("if", new List<object?> { false, "a", false, "b", "c" }))).ShouldBe("c");
        Eval(M(("if", new List<object?> { false, "a" }))).ShouldBeNull();
    }

    [Theory]
    [InlineData("==", 3L, "3", true)]
    [InlineData("===", 3L, "3", false)]
    [InlineData("===", 3L, 3.0, true)]
    [InlineData("!=", "a", "b", true)]
    [InlineData("!==", "a", "a", false)]
    [InlineData("<", 2L, 3L, true)]
    [InlineData("<=", 3L, 3L, true)]
    [InlineData(">", "b", "a", true)]
    [InlineData(">=", 2L, 3L, false)]
    [InlineData("<", null, 3L, false)]
    public void Comparisons(string op, object? a, object? b, bool expected) =>
        Eval(M((op, new List<object?> { a, b }))).ShouldBe(expected);

    [Fact]
    public void And_or_short_circuit_and_return_the_deciding_operand()
    {
        Eval(M(("and", new List<object?> { true, "x", 0L }))).ShouldBe(0L);
        Eval(M(("or", new List<object?> { 0L, "", "y", "z" }))).ShouldBe("y");
        Eval(M(("or", new List<object?> { false, false }))).ShouldBe(false);
    }

    [Fact]
    public void Operators_nest_inside_data_maps()
    {
        var r = (Dictionary<string, object?>)Eval(M(("priority", M(("var", "target.n")))))!;
        r["priority"].ShouldBe(3L);
    }

    [Fact]
    public void Wrong_operand_count_is_a_violation() =>
        JsonLogic.Eval(M(("<", new List<object?> { 1L })), Data).Violation!.Code.ShouldBe("invalid-expression");
}
