using System.Text.Json;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Workflows;

// Loads the definition all-or-nothing: YAML → schema → DTO → stage schemas and guards → Domain invariants.
// A missing, unreadable or empty file faults; a definition that fails any check returns every violation.
public sealed class YamlWorkflowDefinitionReader(IOptionsMonitor<WorkflowOptions> options, ICommandCatalog? commands = null)
{
    public async Task<Outcome<LoadedWorkflow>> ReadAsync(string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        return Parse(await File.ReadAllTextAsync(full, ct).ConfigureAwait(false), Path.GetDirectoryName(full)!);
    }

    // Synchronous: ScopedWorkflowRuntime rebuilds this per call, alongside its own throw-on-failure style.
    public Outcome<LoadedWorkflow> Read(string path)
    {
        var full = Path.GetFullPath(path);
        return Parse(File.ReadAllText(full), Path.GetDirectoryName(full)!);
    }

    // baseDirectory resolves stage output-schema paths.
    public Outcome<LoadedWorkflow> Parse(string yaml, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var current = options.CurrentValue;
        var parsed = YamlTree.Parse(yaml, current.MaxDefinitionLength, current.MaxDefinitionDepth);
        if (parsed is Outcome<YamlTree>.Failed malformed)
        {
            return Outcome.Fail<LoadedWorkflow>(malformed.Violations);
        }

        var tree = ((Outcome<YamlTree>.Ok)parsed).Value;
        var stateTree = IsStateTree(tree.Root);
        var shape = DefinitionSchema.Check(tree, stateTree);
        if (shape.Count > 0)
        {
            return Outcome.Fail<LoadedWorkflow>(shape);
        }

        var treeViolations = new List<Violation>();
        var dto = stateTree ? Expand(tree, treeViolations) : tree.Root.Deserialize<WorkflowDto>(WorkflowDto.Json)
            ?? throw new InvalidOperationException("The definition root deserialized to null.");
        var (schemas, loaded) = StageSchemas.Compile(dto, tree, baseDirectory);
        IReadOnlyList<Violation> schemaViolations = [.. treeViolations, .. loaded];
        var guards = new GuardResolver(schemas);
        var expressions = new JsonLogicExpressionCompiler(current.ExpressionOperators ?? JsonLogicExpressionCompiler.Supported);
        var mapped = new DefinitionMapper(tree, guards, expressions, current.DefaultLeaseDuration, commands).Map(dto);

        return (schemaViolations, mapped) switch
        {
            ({ Count: 0 }, Outcome<WorkflowDefinition>.Ok ok) => Outcome.Ok(new LoadedWorkflow(ok.Value, guards)),
            (_, Outcome<WorkflowDefinition>.Failed failed) => Outcome.Fail<LoadedWorkflow>([.. schemaViolations, .. failed.Violations]),
            _ => Outcome.Fail<LoadedWorkflow>(schemaViolations),
        };
    }

    // The state tree names its states as a map; the stage format lists them.
    private static bool IsStateTree(JsonElement root) =>
        root.TryGetProperty("types", out var types) && types.ValueKind == JsonValueKind.Object
        && types.EnumerateObject().Any(t => t.Value.ValueKind == JsonValueKind.Object
            && t.Value.TryGetProperty("states", out var states) && states.ValueKind == JsonValueKind.Object);

    private static WorkflowDto Expand(YamlTree tree, List<Violation> violations)
    {
        var parsed = tree.Root.Deserialize<TreeDto>(WorkflowDto.Json)
            ?? throw new InvalidOperationException("The definition root deserialized to null.");
        var compiler = new TreeCompiler(tree);
        var dto = compiler.Compile(parsed);
        violations.AddRange(compiler.Violations);
        return dto;
    }
}
