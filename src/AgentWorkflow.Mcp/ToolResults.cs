using System.Text.Json;
using System.Text.Json.Serialization;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Primitives;
using ModelContextProtocol.Protocol;

namespace AgentWorkflow.Mcp;

// Outcome → tool result. Every violation is a tool error carrying code, message and target; nothing else leaks.
public static class ToolResults
{
    public static readonly ViolationCode InternalError = new("internal-error");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static CallToolResult From<T>(Outcome<T> outcome) => outcome switch
    {
        Outcome<T>.Ok ok => Success(ok.Value),
        Outcome<T>.Failed failed => Error(failed.Violations),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown outcome."),
    };

    // structuredContent must be a JSON object, so a list goes under "items".
    private static CallToolResult Success<T>(T value)
    {
        var element = JsonSerializer.SerializeToElement(value, Json);
        if (element.ValueKind == JsonValueKind.Array)
        {
            element = JsonSerializer.SerializeToElement(new { Items = element }, Json);
        }

        return new() { Content = [new TextContentBlock { Text = element.GetRawText() }], StructuredContent = element };
    }

    public static CallToolResult Error(IEnumerable<Violation> violations) =>
        new() { IsError = true, Content = [Text(new { Violations = ViolationView.Of(violations) })] };

    // The caller gets the exception's message so it can act without reading the log; the stack stays in the log.
    // The call's own token is the one secret the message could echo back.
    public static CallToolResult Internal(Exception exception, string? token)
    {
        var message = string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message;
        if (!string.IsNullOrEmpty(token))
        {
            message = message.Replace(token, "[token]", StringComparison.Ordinal);
        }

        return Error([new Violation(InternalError, $"Unexpected failure: {message}", null)]);
    }

    public static CallToolResult StoreUnavailable() =>
        Error([new Violation(ViolationCode.StoreUnavailable, "The work-item store is unreachable or refused the server; see the server log.", null)]);

    private static TextContentBlock Text<T>(T value) => new() { Text = JsonSerializer.Serialize(value, Json) };
}
