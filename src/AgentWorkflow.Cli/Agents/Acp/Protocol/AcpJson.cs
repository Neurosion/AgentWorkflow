using System.Text.Json;

namespace AgentWorkflow.Cli.Agents.Acp.Protocol;

// ACP members are camelCase; the generated types name only the members that differ (e.g. _meta). Optional members
// are skipped when null by attribute: ACP treats an absent member and a null one differently.
public static class AcpJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.General) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
}
