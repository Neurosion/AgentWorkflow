using Shouldly;
namespace AgentWorkflow.Core.Tests;

// ValidatingExecutor over a recording stub executor (the only double).
public sealed class ValidatingExecutorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Stub(Outcome<ExecResult> result) : IPlanExecutor<Plan>
    {
        public int Calls;

        public Task<Outcome<ExecResult>> Execute(Plan plan, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private static Plan PlanWith(params Finding[] findings) => new("p", [], [], [], findings, [], []);

    private static Finding F(string code, Severity s) => new(new Violation(code, code + " msg"), s);

    private static readonly Outcome<ExecResult> Fine = new Outcome<ExecResult>.Ok(new ExecResult(["x"], [], ["pre"], false));

    [Fact]
    public async Task Error_finding_blocks_and_inner_is_never_called()
    {
        var inner = new Stub(Fine);

        var r = await new ValidatingExecutor<Plan>(inner).Execute(PlanWith(F("e1", Severity.Error), F("w1", Severity.Warning), F("e2", Severity.Error)), Ct);

        r.Violation!.Code.ShouldBe("plan-invalid");
        r.Violation.Message.ShouldContain("e1");
        r.Violation.Message.ShouldContain("e2");
        r.Violation.Message.ShouldNotContain("w1");
        inner.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Warnings_are_appended_to_inner_warnings()
    {
        var r = await new ValidatingExecutor<Plan>(new Stub(Fine)).Execute(PlanWith(F("w1", Severity.Warning)), Ct);

        r.IsOk.ShouldBeTrue();
        r.Value!.Applied.ShouldBe(["x"]);
        r.Value.Warnings.Count.ShouldBe(2);
        r.Value.Warnings[0].ShouldBe("pre");
        r.Value.Warnings[1].ShouldContain("w1");
    }

    [Fact]
    public async Task No_findings_passes_through_unchanged()
    {
        var r = await new ValidatingExecutor<Plan>(new Stub(Fine)).Execute(PlanWith(), Ct);
        r.Value!.Applied.ShouldBe(Fine.Value!.Applied);
        r.Value.Warnings.ShouldBe(Fine.Value.Warnings);
    }

    [Fact]
    public async Task Inner_violation_is_returned_as_is()
    {
        var bad = Outcome<ExecResult>.Fail("plan-stale", "old");
        var r = await new ValidatingExecutor<Plan>(new Stub(bad)).Execute(PlanWith(F("w1", Severity.Warning)), Ct);
        r.Violation!.Code.ShouldBe("plan-stale");
    }
}
