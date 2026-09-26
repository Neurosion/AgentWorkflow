using AgentWorkflow.Domain.Primitives;
using Json.Schema;

namespace AgentWorkflow.Infrastructure.Workflows;

// The embedded workflow.schema.json: shape, closed values and scalar-or-list unions, checked before mapping.
internal static class DefinitionSchema
{
    private const string Resource = "AgentWorkflow.Infrastructure.Workflows.workflow.schema.json";

    private static readonly Lazy<JsonSchema> Schema = new(Load);

    public static IReadOnlyList<Violation> Check(YamlTree tree) =>
        [.. SchemaErrors.Of(Schema.Value, tree.Root).Select(e => tree.Locate(e.Pointer, e.Message))];

    private static JsonSchema Load()
    {
        using var stream = typeof(DefinitionSchema).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"Embedded resource '{Resource}' is missing.");
        using var reader = new StreamReader(stream);
        return JsonSchema.FromText(reader.ReadToEnd(), new BuildOptions { SchemaRegistry = new SchemaRegistry() });
    }
}
