using System.Text.Json;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Application.Primitives;

namespace AgentWorkflow.Application.Views;

// State: where the item sits after the claim. Moves and Context: what the holder fires and reads there, so no follow-up reads.
public sealed record ClaimView(string Item, string Type, string? Parent, IReadOnlyList<string>? FileScope, DateTimeOffset LeaseExpires,
    string State, IReadOnlyList<StageMoveView> Moves, ContextView Context, IReadOnlyList<string>? Warnings = null);
