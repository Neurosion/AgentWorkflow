using AgentWorkflow.Domain.Primitives;
using Json.Schema;

namespace AgentWorkflow.Infrastructure.Workflows;

// The embedded workflow.schema.json (stages) or tree.schema.json (state tree): shape, closed values and
// scalar-or-list unions, checked before mapping.
internal static class DefinitionSchema
{
    private const string Prefix = "AgentWorkflow.Infrastructure.Workflows.";

    private static readonly Lazy<JsonSchema> Stages = new(() => Load("workflow.schema.json"));

    private static readonly Lazy<JsonSchema> Tree = new(() => Load("tree.schema.json"));

    public static IReadOnlyList<Violation> Check(YamlTree tree, bool stateTree = false) =>
        [.. SchemaErrors.Of((stateTree ? Tree : Stages).Value, tree.Root).Select(e => tree.Locate(e.Pointer, e.Message))];

    private static JsonSchema Load(string file)
    {
        var resource = Prefix + file;
        using var stream = typeof(DefinitionSchema).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded resource '{resource}' is missing.");
        using var reader = new StreamReader(stream);
        return JsonSchema.FromText(reader.ReadToEnd(), new BuildOptions { SchemaRegistry = new SchemaRegistry() });
    }
}
