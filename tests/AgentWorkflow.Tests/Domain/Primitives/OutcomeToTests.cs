using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

public class OutcomeToTests
{
    private static Violation V(string message) => new(ViolationCode.Rejected, message, null);

    [Fact]
    public void An_ok_outcome_maps_its_value()
    {
        var mapped = Outcome.Ok(2).To(v => $"n{v}");

        mapped.ShouldBeOfType<Outcome<string>.Ok>().Value.ShouldBe("n2");
    }

    [Fact]
    public void A_failed_outcome_keeps_its_violations_and_never_calls_mapOk()
    {
        var called = false;

        var mapped = Outcome.Fail<int>(V("a"), V("b")).To(v => { called = true; return v; });

        called.ShouldBeFalse();
        mapped.ShouldBeOfType<Outcome<int>.Failed>().Violations.Select(v => v.Message).ShouldBe(["a", "b"]);
    }

    [Fact]
    public void A_failed_outcome_passes_through_mapFailed()
    {
        var mapped = Outcome.Fail<int>(V("a"), V("b")).To(v => v, vs => vs.Select(x => V(x.Message + "!")));

        mapped.ShouldBeOfType<Outcome<int>.Failed>().Violations.Select(v => v.Message).ShouldBe(["a!", "b!"]);
    }

    [Fact]
    public void An_ok_outcome_ignores_mapFailed()
    {
        var called = false;

        var mapped = Outcome.Ok(1).To(v => v, vs => { called = true; return vs; });

        called.ShouldBeFalse();
        mapped.ShouldBeOfType<Outcome<int>.Ok>().Value.ShouldBe(1);
    }

    [Fact]
    public void The_result_type_can_widen_to_a_base_type()
    {
        var mapped = Outcome.Ok("x").To<object>(v => v);

        mapped.ShouldBeOfType<Outcome<object>.Ok>().Value.ShouldBe("x");
    }
}
