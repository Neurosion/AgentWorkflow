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
        var full = Path.GetFullPath(baseDirectory);
        var root = Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
        foreach (var (typeName, type) in dto.Types)
        {
            var stages = YamlPath.Key(YamlPath.Key("types", typeName), "stages");
            var references = type.Stages
                .Select((s, i) => (s.OutputSchema, Path: YamlPath.Key(YamlPath.Index(stages, i), "output-schema")))
                .Concat(type.Transitions.Where(t => t.Compiled).Select(t => (t.OutputSchema, Path: YamlPath.Key(t.Path ?? "", "output"))));
            foreach (var (schemaReference, path) in references)
            {
                if (schemaReference is not { } reference)
                {
                    continue;
                }

                var file = Path.GetFullPath(Path.Combine(root, reference));
                if (Path.IsPathRooted(reference) || !file.StartsWith(root, StringComparison.Ordinal))
                {
                    violations.Add(tree.At(path, ViolationCode.Rejected, $"Output schema '{reference}' is outside the definitions folder."));
                    continue;
                }

                if (!byFile.TryGetValue(file, out var schema))
                {
                    try
                    {
                        schema = byFile[file] = JsonSchema.FromText(File.ReadAllText(file), build, new Uri(file));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or JsonSchemaException)
                    {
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
