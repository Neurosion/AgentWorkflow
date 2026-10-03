using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Commands;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp;

// samples/features/ holds one small workflow per feature. Each must load, and together they must use every key the schema defines.
public class FeatureSampleTests
{
    private static readonly string Dir = Path.Combine(WorkflowYaml.SampleDir, "features");

    private static readonly YamlCommandCatalog Catalog = ((Outcome<YamlCommandCatalog>.Ok)YamlCommandCatalog.Load(
        Path.Combine(WorkflowYaml.SampleDir, "commands.yaml"), new CommandHost(_ => "set", _ => true, true))).Value;

    public static IEnumerable<TheoryDataRow<string>> Samples() =>
        Directory.GetFiles(Dir, "*.workflow.yaml").Order().Select(f => new TheoryDataRow<string>(Path.GetFileName(f)));

    [Theory]
    [MemberData(nameof(Samples))]
    public void Sample_loads(string file) =>
        WorkflowYaml.Loaded(WorkflowYaml.Reader(commands: Catalog).Read(Path.Combine(Dir, file)));

    [Fact]
    public void Every_schema_key_is_shown_by_some_sample()
    {
        var text = string.Join('\n', Directory.GetFiles(Dir, "*.workflow.yaml").Select(File.ReadAllText));
        var missing = SchemaKeys().Where(k => !Regex.IsMatch(text, $@"(?<![\w-]){Regex.Escape(k)}\s*:")).Order().ToList();

        missing.ShouldBeEmpty("schema keys with no sample: " + string.Join(", ", missing));
    }

    private static HashSet<string> SchemaKeys()
    {
        var keys = new HashSet<string>();
        Walk(JsonDocument.Parse(File.ReadAllText(WorkflowYaml.SchemaPath)).RootElement);
        return keys;

        void Walk(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject())
                    {
                        if (p.Name == "properties" && p.Value.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var k in p.Value.EnumerateObject())
                            {
                                keys.Add(k.Name);
                            }
                        }

                        Walk(p.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var x in e.EnumerateArray())
                    {
                        Walk(x);
                    }

                    break;
            }
        }
    }
}
