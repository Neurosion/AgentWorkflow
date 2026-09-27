using System.Text.Json;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Workflows;

// Loads the definition all-or-nothing: YAML → schema → DTO → stage schemas and guards → Domain invariants.
// A missing, unreadable or empty file faults; a definition that fails any check returns every violation.
public sealed class YamlWorkflowDefinitionReader(IOptionsMonitor<WorkflowOptions> options)
{
    public async Task<Outcome<LoadedWorkflow>> ReadAsync(CancellationToken ct)
    {
        var path = FullPath();
        return Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), Path.GetDirectoryName(path)!);
    }

    // For composition, which runs before any host (and its async start) exists.
    public Outcome<LoadedWorkflow> Read()
    {
        var path = FullPath();
        return Parse(File.ReadAllText(path), Path.GetDirectoryName(path)!);
    }

    private string FullPath() => Path.GetFullPath(options.CurrentValue.Path);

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
        var shape = DefinitionSchema.Check(tree);
        if (shape.Count > 0)
        {
            return Outcome.Fail<LoadedWorkflow>(shape);
        }

        var dto = tree.Root.Deserialize<WorkflowDto>(WorkflowDto.Json)
            ?? throw new InvalidOperationException("The definition root deserialized to null.");
        var (schemas, schemaViolations) = StageSchemas.Compile(dto, tree, baseDirectory);
        var guards = new GuardResolver(schemas);
        var expressions = new JsonLogicExpressionCompiler(current.ExpressionOperators ?? JsonLogicExpressionCompiler.Supported);
        var mapped = new DefinitionMapper(tree, guards, expressions, current.DefaultLeaseDuration).Map(dto);

        return (schemaViolations, mapped) switch
        {
            ({ Count: 0 }, Outcome<WorkflowDefinition>.Ok ok) => Outcome.Ok(new LoadedWorkflow(ok.Value, guards)),
            (_, Outcome<WorkflowDefinition>.Failed failed) => Outcome.Fail<LoadedWorkflow>([.. schemaViolations, .. failed.Violations]),
            _ => Outcome.Fail<LoadedWorkflow>(schemaViolations),
        };
    }
}
