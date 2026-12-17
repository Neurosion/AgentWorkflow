using System.Text.Json;
using AgentWorkflow.Application.Primitives;

namespace AgentWorkflow.Application.Views;

public sealed record CreateItemView(string Id, string Type, string State);
