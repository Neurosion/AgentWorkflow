using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentWorkflow.Cli.Agents.Acp.Protocol;

// Wire form of ACP string enums whose values are the snake_case of the member name.
internal sealed class SnakeCaseEnumConverter<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.SnakeCaseLower)
    where T : struct, Enum;
