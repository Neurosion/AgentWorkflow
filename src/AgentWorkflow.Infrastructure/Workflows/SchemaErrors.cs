using System.Text.Json;
using System.Text.RegularExpressions;
using Json.Schema;

namespace AgentWorkflow.Infrastructure.Workflows;

// Every error of one evaluation, keyed by RFC 6901 instance pointer.
internal static partial class SchemaErrors
{
    private const string AdditionalProperties = "/additionalProperties";

    // Applicator summaries ("some properties failed") only repeat the leaf errors.
    private static readonly EvaluationOptions Options = new()
    {
        OutputFormat = OutputFormat.Hierarchical,
        IncludeApplicatorErrors = false,
        RequireFormatValidation = true,
    };

    public static IReadOnlyList<(string Pointer, string Message)> Of(JsonSchema schema, JsonElement instance)
    {
        var results = schema.Evaluate(instance, Options);
        return [.. Failing(results)
            .SelectMany(node => (node.Errors ?? new Dictionary<string, string>())
                .Select(error => (Pointer: node.InstanceLocation.ToString(), Message: Message(node, error.Value))))
            .Distinct()];
    }

    // Branches of a oneOf/anyOf that some sibling branch satisfied aren't errors.
    private static IEnumerable<EvaluationResults> Failing(EvaluationResults node) =>
        node.IsValid
            ? []
            : [node, .. (node.Details ?? [])
                .GroupBy(d => Branch().Match(d.EvaluationPath.ToString()) is { Success: true } m ? m.Groups[1].Value : null)
                .Where(g => g.Key is null || !g.Any(d => d.IsValid))
                .SelectMany(g => g)
                .SelectMany(Failing)];

    // `additionalProperties: false` reports only "false schema"; name the key instead.
    private static string Message(EvaluationResults node, string message)
    {
        var pointer = node.InstanceLocation.ToString();
        return node.EvaluationPath.ToString().EndsWith(AdditionalProperties, StringComparison.Ordinal)
            ? $"Unknown key '{Unescape(pointer[(pointer.LastIndexOf('/') + 1)..])}'."
            : message;
    }

    private static string Unescape(string segment) =>
        segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);

    [GeneratedRegex(@"^(.*/(?:oneOf|anyOf))/\d+$")]
    private static partial Regex Branch();
}
