using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Refuses a plan with any Error finding (inner never runs). Warning findings ride along in ExecResult.Warnings.
public sealed class ValidatingExecutor<TPlan>(IPlanExecutor<TPlan> inner) : IPlanExecutor<TPlan>
    where TPlan : IValidated
{
    public async Task<Outcome<ExecResult>> Execute(TPlan plan, CancellationToken ct = default)
    {
        var errors = plan.Findings.Where(f => f.Severity == Severity.Error).ToList();
        if (errors.Count > 0)
            return Outcome<ExecResult>.Fail("plan-invalid", $"Plan has errors: {string.Join(", ", errors.Select(f => f.Violation.Code))}.");

        var result = await inner.Execute(plan, ct);
        if (!result.IsOk) return result;
        var warnings = plan.Findings.Where(f => f.Severity == Severity.Warning).Select(f => $"{f.Violation.Code}: {f.Violation.Message}");
        return new Outcome<ExecResult>.Ok(result.Value! with { Warnings = [.. result.Value.Warnings, .. warnings] });
    }
}
