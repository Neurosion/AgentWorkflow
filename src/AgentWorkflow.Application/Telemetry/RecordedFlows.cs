using System.Diagnostics;
using System.Text.Json;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;
using ItemView = AgentWorkflow.Application.Views.ItemView;

namespace AgentWorkflow.Application.Telemetry;

// Reports the flows a host calls without going through ToolCalls (aw improve) to the same call log, under the tool each flow
// backs, so those calls carry the core tags like any other. A sink failure never fails the flow.
public sealed class FlowCallRecorder(ICallLog log, string workflow, string host, Actor actor, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<Outcome<T>> RunAsync<T>(
        string tool, string? item, Func<Task<Outcome<T>>> call, Func<T, (string? Item, string Type, string State)>? facts = null, string? trigger = null)
    {
        using var traced = CallTelemetry.BeginCall(tool, host, workflow, actor.Role.Value, item, trigger);
        var started = Stopwatch.GetTimestamp();
        var result = await call();
        try
        {
            (string? Item, string Type, string State) seen = result.IsOk && facts is not null ? facts(result.Value!) : (item, "", "");
            log.Record(new CallRecord(
                _clock.GetUtcNow(),
                tool,
                workflow,
                actor.Role.Value,
                actor.Id.Value,
                seen.Item ?? item,
                !result.IsOk,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                0,
                0,
                0,
                ViolationCodes: result.IsOk ? null : [.. result.Violations.Select(v => v.Code)],
                ItemType: seen.Type,
                State: seen.State,
                Host: host,
                Rules: result.IsOk ? null : DistinctRules(result.Violations),
                Targets: result.IsOk ? null : [.. result.Violations.Select(v => v.Target)]));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Telemetry is optional; the flow has already answered.
        }

        return result;
    }

    private static IReadOnlyList<string>? DistinctRules(IEnumerable<Violation> violations)
    {
        var rules = violations.SelectMany(v => v.Rules ?? []).Distinct(StringComparer.Ordinal).ToList();
        return rules.Count == 0 ? null : rules;
    }
}

public sealed class RecordedGetItemFlow(IGetItemFlow inner, FlowCallRecorder recorder) : IGetItemFlow
{
    public Task<Outcome<ItemView>> RunAsync(string? item, bool includeTerminal, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        recorder.RunAsync(ToolNames.GetItem, item, () => inner.RunAsync(item, includeTerminal, from, to, ct), v => (v.Id, v.Type, v.State));
}

public sealed class RecordedQueryFlow(IQueryFlow inner, FlowCallRecorder recorder) : IQueryFlow
{
    public Task<Outcome<QueryResult>> RunAsync(WorkItemSearch query, CancellationToken ct) =>
        recorder.RunAsync(ToolNames.QueryWorkItems, null, () => inner.RunAsync(query, ct));
}

public sealed class RecordedSubmitFlow(ISubmitFlow inner, FlowCallRecorder recorder) : ISubmitFlow
{
    public Task<Outcome<SubmitView>> RunAsync(string? id, JsonElement output, string? trigger, bool dryRun, CancellationToken ct) =>
        recorder.RunAsync(ToolNames.Submit, id, () => inner.RunAsync(id, output, trigger, dryRun, ct), v => (v.Item, "", v.State), trigger);
}
