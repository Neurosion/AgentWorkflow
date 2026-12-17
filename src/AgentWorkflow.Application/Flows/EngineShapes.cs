using System.Text.Json;
using AgentWorkflow.Application.Workflows;

namespace AgentWorkflow.Application.Flows;

// The one-line sketch of an output schema that claim views show. Rendering lives in Core; Flows reach it through here.
internal static class EngineShapes
{
    public static string? Render(object? schema) =>
        schema is null ? null : SchemaShape.Render(JsonSerializer.SerializeToElement(schema));
}
