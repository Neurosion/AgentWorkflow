using System.Text.Json;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Primitives;

namespace AgentWorkflow.Application.Views;

public sealed record WarningView(string Entry, string Message, string Matches);

public sealed record StepView(string Item, string From, string To);

// Steps = every state change the whole cascade plans, in order; with DryRun nothing was written.
// Moves = the submit moves the actor's role has on the item's new state (as the claim result lists them); Done = true when it has none left (absent otherwise).
// Both are absent on a dry run, where the item has not moved.
public sealed record SubmitView(
    string Item, string State, IReadOnlyList<string> Created, IReadOnlyList<string> Moved, IReadOnlyList<ViolationView> Unfired,
    IReadOnlyList<StepView> Steps, bool DryRun, DateTimeOffset? LeaseExpires = null)
{
    public IReadOnlyList<WarningView> Warnings { get; init; } = [];

    public IReadOnlyList<StageMoveView>? Moves { get; init; }

    public bool? Done { get; init; }
}
