using System.Text.Json;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Json.Schema;

namespace AgentWorkflow.Infrastructure.Workflows;

// Compiles every stage's output-schema at load, so a missing or broken schema fails load, not a submit.
internal static class StageSchemas
{
    public static (IReadOnlyDictionary<SchemaRef, JsonSchema> Schemas, IReadOnlyList<Violation> Violations) Compile(
        WorkflowDto dto, YamlTree tree, string baseDirectory)
    {
        // One registry per load: a schema $id may repeat across reloads but not within one.
        var build = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        var byFile = new Dictionary<string, JsonSchema>(StringComparer.Ordinal);
        var schemas = new Dictionary<SchemaRef, JsonSchema>();
        var violations = new List<Violation>();
        foreach (var (typeName, type) in dto.Types)
        {
            var stages = YamlPath.Key(YamlPath.Key("types", typeName), "stages");
            for (var i = 0; i < type.Stages.Count; i++)
            {
                if (type.Stages[i].OutputSchema is not { } reference)
                {
                    continue;
                }

                var file = Path.GetFullPath(Path.Combine(baseDirectory, reference));
                if (!byFile.TryGetValue(file, out var schema))
                {
                    try
                    {
                        schema = byFile[file] = JsonSchema.FromText(File.ReadAllText(file), build, new Uri(file));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or JsonSchemaException)
                    {
                        var path = YamlPath.Key(YamlPath.Index(stages, i), "output-schema");
                        violations.Add(tree.At(path, ViolationCode.Rejected, $"Output schema '{reference}' ({file}) can't be loaded: {ex.Message}"));
                        continue;
                    }
                }

                schemas[new SchemaRef(reference)] = schema;
            }
        }

        return (schemas, violations);
    }
}
