using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

public class OutcomeTests
{
    private static Violation V(string message) => new(ViolationCode.Rejected, message, null);

    [Fact]
    public void Combine_all_ok_yields_values_in_order()
    {
        var combined = Outcome.Combine([Outcome.Ok(1), Outcome.Ok(2), Outcome.Ok(3)]);

        combined.ShouldBeOfType<Outcome<IReadOnlyList<int>>.Ok>().Value.ShouldBe([1, 2, 3]);
    }

    [Fact]
    public void Combine_keeps_every_violation_in_order()
    {
        var combined = Outcome.Combine(
        [
            Outcome.Fail<int>(V("a"), V("b")),
            Outcome.Ok(1),
            Outcome.Fail<int>(V("c")),
        ]);

        combined.ShouldBeOfType<Outcome<IReadOnlyList<int>>.Failed>()
            .Violations.Select(v => v.Message).ShouldBe(["a", "b", "c"]);
    }

    [Fact]
    public void Combine_any_failed_is_failed()
    {
        var combined = Outcome.Combine([Outcome.Ok(1), Outcome.Fail<int>(V("x")), Outcome.Ok(2)]);

        combined.ShouldBeOfType<Outcome<IReadOnlyList<int>>.Failed>();
    }

    [Fact]
    public void Combine_empty_is_ok_with_no_values()
    {
        var combined = Outcome.Combine(Array.Empty<Outcome<int>>());

        combined.ShouldBeOfType<Outcome<IReadOnlyList<int>>.Ok>().Value.ShouldBeEmpty();
    }

    [Fact]
    public void Combine_rejects_null_element() =>
        Should.Throw<ArgumentNullException>(() => Outcome.Combine([Outcome.Ok(1), null!]));

    [Fact]
    public void Failed_with_zero_violations_is_not_constructible()
    {
        Should.Throw<ArgumentException>(() => Outcome.Fail<int>());
        Should.Throw<ArgumentException>(() => new Outcome<int>.Failed([]));
    }

    [Fact]
    public void Failed_does_not_alias_callers_list()
    {
        var source = new List<Violation> { V("a") };
        var failed = new Outcome<int>.Failed(source);

        source.Add(V("b"));

        failed.Violations.Count.ShouldBe(1);
    }

    [Fact]
    public void Failed_equality_is_by_violation_sequence()
    {
        Outcome.Fail<int>(V("a"), V("b")).ShouldBe(Outcome.Fail<int>(V("a"), V("b")));
        Outcome.Fail<int>(V("a"), V("b")).ShouldNotBe(Outcome.Fail<int>(V("b"), V("a")));
    }
}
