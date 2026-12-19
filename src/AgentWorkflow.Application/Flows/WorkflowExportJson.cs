using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentWorkflow.Application.Flows;

// The export as bytes-to-be: fixed options so one definition always gives the same text. Two-space indent, `\n` newlines, nulls
// omitted, default encoder (non-ASCII and `<`, `>`, `&`, `'` as \uXXXX), one trailing newline. No clock, path or version enters it.
public static class WorkflowExportJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        IndentSize = 2,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(WorkflowExportDocument document) => JsonSerializer.Serialize(document, Options) + "\n";
}
