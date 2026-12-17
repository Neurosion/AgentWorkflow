using System.Diagnostics;
using System.Diagnostics.Metrics;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Application.Telemetry;

namespace AgentWorkflow.Cli.Agents.Run;

// The one definition of "tokens" shared by both sides of the workflow-vs-Claude drift comparison: input + output + cache
// creation, never cache reads. UsageFields names them in a stream-json usage object (the run side, totalled by
// StreamJsonTracker); ClaudeTypes names them as `type` values of claude_code_token_usage_tokens_total (the Claude side).
public static class RunTokenBasis
{
    public static readonly IReadOnlyList<string> UsageFields = ["input_tokens", "output_tokens", "cache_creation_input_tokens"];

    public static readonly IReadOnlyList<string> ClaudeTypes = ["input", "output", "cacheCreation"];
}

// Decorates the run log: each launch goes through the same call path as a tool call (ICallLog, so the core metrics and span with
// the same tags: workflow, item, type, state, role, actor, tool, outcome, host), then adds its tokens and turns as run-namespaced
// extras, so run totals can be set beside Claude's own usage for the same item.
public sealed class LaunchTelemetryRunLog(IRunLog inner, ICallLog calls, string workflow) : IRunLog
{
    private static readonly Meter Meter = new(TelemetryNames.MeterName);
    private static readonly Counter<long> Tokens = Meter.CreateCounter<long>(TelemetryNames.Run.Tokens, description: "Tokens (input + output + cache creation) spent by run-loop launches.");
    private static readonly Counter<long> Turns = Meter.CreateCounter<long>(TelemetryNames.Run.Turns, description: "Turns taken by run-loop launches.");

    public async Task<Violation?> AppendAsync(RunRecord record, CancellationToken ct)
    {
        var written = await inner.AppendAsync(record, ct);
        var call = new CallRecord(
            record.EndedAt,
            TelemetryNames.LaunchTool,
            workflow,
            record.Role,
            record.Actor,
            string.IsNullOrWhiteSpace(record.Item) ? null : record.Item,
            record.Exit.Kind != ExitKind.Completed,
            (long)Math.Max(0, (record.EndedAt - record.StartedAt).TotalMilliseconds),
            0,
            0,
            0,
            ItemType: record.ItemType,
            State: record.State,
            Host: TelemetryNames.Hosts.Run,
            Outcome: Outcome(record.Exit.Kind));
        calls.Record(call);
        var tags = CoreTelemetry.CoreTags(call);
        Tokens.Add(Math.Max(0, record.Exit.Tokens ?? 0), tags);
        Turns.Add(Math.Max(0, record.Exit.Turns ?? 0), tags);
        return written;
    }

    public Task<Outcome<IReadOnlyDictionary<string, int>>> ReadAttemptsAsync(CancellationToken ct) => inner.ReadAttemptsAsync(ct);

    private static string Outcome(ExitKind kind) => kind switch
    {
        ExitKind.Completed => TelemetryNames.Outcomes.Completed,
        ExitKind.Failed => TelemetryNames.Outcomes.Failed,
        ExitKind.CapReached => TelemetryNames.Outcomes.CapReached,
        ExitKind.Stopped => TelemetryNames.Outcomes.Stopped,
        _ => TelemetryNames.Outcomes.Failed,
    };
}
