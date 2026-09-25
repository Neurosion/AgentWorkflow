using System.Text.Json;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

public sealed record SearchHit(string Filename, JsonElement Result);
