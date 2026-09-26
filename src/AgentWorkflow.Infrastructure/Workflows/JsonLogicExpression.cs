using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Json.Logic;

namespace AgentWorkflow.Infrastructure.Workflows;

internal sealed class JsonLogicExpression(JsonNode rule) : IValueExpression
{
    public Outcome<JsonNode?> Evaluate(JsonObject data)
    {
        try
        {
            return Outcome.Ok(JsonLogic.Apply(rule, data)?.DeepClone());
        }
        catch (JsonLogicException ex)
        {
            return Outcome.Fail<JsonNode?>(new Violation(ViolationCode.Rejected, $"Expression failed: {ex.Message}", null));
        }
    }
}
