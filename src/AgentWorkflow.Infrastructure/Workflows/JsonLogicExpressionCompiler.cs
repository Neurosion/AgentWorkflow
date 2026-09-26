using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Infrastructure.Workflows;

// Own walk over the rule, not the library's registry, so the allowlist holds whatever operators a library version adds.
// Depth needs no check here: the YAML pre-scan already bounds nesting.
internal sealed class JsonLogicExpressionCompiler(IReadOnlyCollection<string> operators)
{
    private const string Var = "var";

    public static IReadOnlyList<string> Supported { get; } = [Var, "if", "==", "!=", "===", "!==", "<", "<=", ">", ">=", "and", "or"];

    // Scalars are literals, so load checks can see a literal status.
    public Outcome<IValueExpression> Compile(JsonNode? rule)
    {
        if (rule is not (JsonObject or JsonArray))
        {
            return Outcome.Ok<IValueExpression>(new LiteralExpression(rule?.DeepClone()));
        }

        var errors = new List<string>();
        Walk(rule, errors);
        return errors.Count == 0
            ? Outcome.Ok<IValueExpression>(new JsonLogicExpression(rule.DeepClone()))
            : Outcome.Fail<IValueExpression>(errors.Select(e => new Violation(ViolationCode.SchemaInvalid, e, null)));
    }

    private void Walk(JsonNode? node, List<string> errors)
    {
        switch (node)
        {
            case JsonArray items:
                foreach (var item in items)
                {
                    Walk(item, errors);
                }

                break;
            case JsonObject { Count: not 1 }:
                errors.Add("An operation needs exactly one operator key.");
                break;
            case JsonObject operation:
                var (name, args) = operation.Single();
                if (!operators.Contains(name))
                {
                    errors.Add($"Operator '{name}' is not allowed; allowed are [{string.Join(", ", operators)}].");
                }
                else if (name == Var)
                {
                    Variable(args, errors);
                }
                else
                {
                    Walk(args, errors);
                }

                break;
        }
    }

    // `var` reads a dotted path (optionally with a default) under one of the effect scope's roots.
    private void Variable(JsonNode? args, List<string> errors)
    {
        var (path, fallback) = args is JsonArray { Count: 1 or 2 } list ? (list[0], list.Count == 2 ? list[1] : null) : (args, null);
        if (path is not JsonValue value || !value.TryGetValue<string>(out var text))
        {
            errors.Add($"'{Var}' needs a string path under [{string.Join(", ", EffectScope.Roots)}].");
            return;
        }

        var root = text.Split('.')[0];
        if (!EffectScope.Roots.Contains(root))
        {
            errors.Add($"'{Var}' root '{root}' is unknown; roots are [{string.Join(", ", EffectScope.Roots)}].");
        }

        Walk(fallback, errors);
    }
}
