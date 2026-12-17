using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.Obsidian;

namespace AgentWorkflow.Composition;

// Times every Obsidian CLI eval (CallTelemetry.BeginBackendCall), counted against the call it runs in. Here, not in the store, so the
// store names no telemetry library; the gate wait comes from the runner's OnGateWait seam.
internal sealed class TracedObsidianRunner(IObsidianRunner inner) : IObsidianRunner
{
    public Task<Outcome<string>> Eval(string code, CancellationToken ct = default) =>
        CallTelemetry.Enabled ? Timed(code, ct) : inner.Eval(code, ct);

    private async Task<Outcome<string>> Timed(string code, CancellationToken ct)
    {
        using var step = CallTelemetry.BeginBackendCall();
        try
        {
            var result = await inner.Eval(code, ct);
            if (!result.IsOk) step?.Fail(result.Violation!.Code);
            return result;
        }
        catch (Exception e)
        {
            step?.Fail(e.GetType().Name);
            throw;
        }
    }
}
