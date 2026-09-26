using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using Json.Schema;

namespace AgentWorkflow.Infrastructure.Workflows;

// Stage output against the stage's JSON Schema; the loader attaches it to the stage role's transitions leaving that stage.
public sealed class OutputSchemaGuard(JsonSchema schema) : IGuard
{
    public const string GuardName = "output-schema";

    public string Name => GuardName;

    public IReadOnlyList<Violation> Check(GuardContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return [.. SchemaErrors.Of(schema, context.Output.Root)
            .Select(e => new Violation(ViolationCode.SchemaInvalid, $"Output {(e.Pointer.Length == 0 ? "(root)" : e.Pointer)}: {e.Message}", e.Pointer))];
    }
}
