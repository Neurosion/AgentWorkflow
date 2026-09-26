using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Port: an adapter compiles expressions at load. Evaluation failures are violations, not exceptions,
// so a bad value rejects the submit instead of faulting it.
public interface IValueExpression
{
    Outcome<JsonNode?> Evaluate(JsonObject data);
}

// A constant; load checks see through it (a literal status needs its effect transitions declared).
public sealed record LiteralExpression(JsonNode? Value) : IValueExpression
{
    public Outcome<JsonNode?> Evaluate(JsonObject data) => Outcome.Ok(Value?.DeepClone());
}
