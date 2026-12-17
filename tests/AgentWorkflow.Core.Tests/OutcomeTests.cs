using Shouldly;

namespace AgentWorkflow.Core.Tests;

// One Outcome/Violation for the whole product: values, one or many violations, optional target.
public class OutcomeTests
{
    private static Violation V(string message) => new(ViolationCode.Rejected, message, null);

    [Fact]
    public void Ok_exposes_value_and_no_violations()
    {
        var ok = Outcome.Ok(7);

        ok.IsOk.ShouldBeTrue();
        ok.Value.ShouldBe(7);
        ok.Violation.ShouldBeNull();
        ok.Violations.ShouldBeEmpty();
        ok.ShouldBeOfType<Outcome<int>.Ok>();
        Outcome<int>.Fail("c", "m").IsOk.ShouldBeFalse();
    }

    [Fact]
    public void Fail_with_code_and_message_has_one_violation_without_target()
    {
        var failed = Outcome<int>.Fail("not-found", "Gone.");

        failed.Violation.ShouldBe(new Violation("not-found", "Gone."));
        failed.Violation!.Target.ShouldBeNull();
        failed.Violations.ShouldHaveSingleItem();
        failed.Value.ShouldBe(0);
    }

    [Fact]
    public void Violation_requires_a_code_and_message()
    {
        Should.Throw<ArgumentException>(() => new Violation("", "m"));
        Should.Throw<ArgumentException>(() => new Violation(" ", "m"));
        Should.Throw<ArgumentException>(() => new Violation(null!, "m"));
        Should.Throw<ArgumentNullException>(() => new Violation("c", null!));
    }

    [Fact]
    public void Violation_carries_an_optional_target()
    {
        new Violation("c", "m", "AW-1").Target.ShouldBe("AW-1");
        new Violation("c", "m").ShouldBe(new Violation("c", "m", null));
    }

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
        combined.Violation!.Message.ShouldBe("a");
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
    public void Equality_is_by_value_and_by_violation_sequence()
    {
        Outcome.Ok(1).ShouldBe(Outcome.Ok(1));
        Outcome.Ok(1).ShouldNotBe(Outcome.Ok(2));
        Outcome.Fail<int>(V("a"), V("b")).ShouldBe(Outcome.Fail<int>(V("a"), V("b")));
        Outcome.Fail<int>(V("a"), V("b")).ShouldNotBe(Outcome.Fail<int>(V("b"), V("a")));
        Outcome.Fail<int>(V("a")).GetHashCode().ShouldBe(Outcome.Fail<int>(V("a")).GetHashCode());
    }

    [Fact]
    public void To_maps_an_ok_value()
    {
        Outcome.Ok(2).To(v => $"n{v}").ShouldBeOfType<Outcome<string>.Ok>().Value.ShouldBe("n2");
    }

    [Fact]
    public void To_keeps_violations_and_never_calls_mapOk_on_failure()
    {
        var called = false;

        var mapped = Outcome.Fail<int>(V("a"), V("b")).To(v => { called = true; return v; });

        called.ShouldBeFalse();
        mapped.ShouldBeOfType<Outcome<int>.Failed>().Violations.Select(v => v.Message).ShouldBe(["a", "b"]);
    }

    [Fact]
    public void To_passes_failure_through_mapFailed_and_ignores_it_on_ok()
    {
        var mapped = Outcome.Fail<int>(V("a"), V("b")).To(v => v, vs => vs.Select(x => V(x.Message + "!")));
        mapped.ShouldBeOfType<Outcome<int>.Failed>().Violations.Select(v => v.Message).ShouldBe(["a!", "b!"]);

        var called = false;
        Outcome.Ok(1).To(v => v, vs => { called = true; return vs; }).ShouldBeOfType<Outcome<int>.Ok>().Value.ShouldBe(1);
        called.ShouldBeFalse();
    }

    [Fact]
    public void To_can_widen_to_a_base_type()
    {
        Outcome.Ok("x").To<object>(v => v).ShouldBeOfType<Outcome<object>.Ok>().Value.ShouldBe("x");
    }

    [Fact]
    public void Well_known_codes_are_unique_kebab_case_and_listed()
    {
        ViolationCode.WellKnown.Distinct().Count().ShouldBe(ViolationCode.WellKnown.Count);
        ViolationCode.WellKnown.ShouldAllBe(c => c.Length > 0 && c == c.ToLowerInvariant() && !c.Contains(' '));
        ViolationCode.WellKnown.ShouldContain(ViolationCode.PartNotReadable);
        ViolationCode.WellKnown.ShouldNotContain(ViolationCode.OutputSchemaLint);
        ViolationCode.WellKnown.ShouldBe(
        [
            "not-found", "not-supported", "precondition-failed", "rejected",
            "undeclared-state", "illegal-transition", "ambiguous-transition",
            "role-denied", "lease-held", "guard-failed", "schema-invalid",
            "unreachable-state", "no-file-scope", "out-of-scope",
            "path-outside-root", "no-ready-task", "dependency-unmet",
            "untracked-history", "malformed-lease",
            "undeclared-type", "illegal-child", "hierarchy-cycle",
            "rollup-blocked", "unfired-rollup", "uncommitted-child",
            "malformed-note", "already-exists", "not-ready", "store-unavailable", "uncommitted-effect", "undeclared-move", "unknown-assignee", "command-failed",
            "cascade-limit", "cascade-cycle", "part-not-readable",
            "children-incomplete", "section-missing", "field-missing", "unresolved-children", "parent-state", "not-a-child", "link-target-invalid", "criteria-uncovered", "compare-failed",
            "part-invalid", "lease-not-held", "lease-not-expired", "iterations-exceeded",
        ]);
    }
}
