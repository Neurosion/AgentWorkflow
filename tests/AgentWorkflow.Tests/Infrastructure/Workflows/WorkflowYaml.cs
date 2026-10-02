using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using AgentWorkflow.Infrastructure.Workflows;
using AgentWorkflow.Tests.Architecture;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Workflows;

internal static class WorkflowYaml
{
    public static readonly string SampleDir = Path.Combine(SourceTree.Root, "samples");
    public static readonly string SamplePath = Path.Combine(SampleDir, "kanban.basic.workflow.yaml");
    public static readonly string SchemaPath = Path.Combine(SourceTree.ProjectDir("AgentWorkflow.Infrastructure"), "Workflows", "workflow.schema.json");

    public static string SampleText { get; } = File.ReadAllText(SamplePath);

    public static LoadedWorkflow Sample { get; } = Loaded(Parse(SampleText));

    public static WorkflowDefinition Definition => Sample.Definition;

    // One staged type with a park plus the flag type: the smallest definition that loads.
    public const string Minimal = """
        id: mini
        flag-type: flag
        types:
          story:
            initial: open
            states:
              - open
              - {name: done, kind: terminal, satisfies-dependencies: true}
              - {name: parked, kind: park}
            transitions:
              - {from: open, to: done, trigger: finish, roles: dev}
              - {from: parked, return-to-origin: true, trigger: answer, roles: human}
            stages:
              - {state: open, role: dev}
          flag:
            id-suffix: F
            initial: open
            states: [open, {name: closed, kind: terminal}]
            transitions:
              - {from: open, to: closed, trigger: close, roles: human}
        children:
          - {parent: "*", child: flag}
        """;

    public static (YamlWorkflowDefinitionReader Reader, string Path) ReaderFor(string? path = null, TimeSpan? lease = null, int? maxLength = null, int? maxDepth = null, string[]? operators = null, ICommandCatalog? commands = null)
    {
        var defaults = new WorkflowOptions();
        var options = Substitute.For<IOptionsMonitor<WorkflowOptions>>();
        options.CurrentValue.Returns(new WorkflowOptions
        {
            DefaultLeaseDuration = lease ?? TimeSpan.FromHours(1),
            MaxDefinitionLength = maxLength ?? defaults.MaxDefinitionLength,
            MaxDefinitionDepth = maxDepth ?? defaults.MaxDefinitionDepth,
            ExpressionOperators = operators,
        });
        return (new YamlWorkflowDefinitionReader(options, commands), path ?? SamplePath);
    }

    public static YamlWorkflowDefinitionReader Reader(string? path = null, TimeSpan? lease = null, int? maxLength = null, int? maxDepth = null, string[]? operators = null, ICommandCatalog? commands = null) =>
        ReaderFor(path, lease, maxLength, maxDepth, operators, commands).Reader;

    public static Outcome<LoadedWorkflow> Parse(string yaml, string? baseDirectory = null, ICommandCatalog? commands = null) =>
        Reader(commands: commands).Parse(yaml, baseDirectory ?? SampleDir);

    public static LoadedWorkflow Loaded(Outcome<LoadedWorkflow> outcome)
    {
        if (outcome is Outcome<LoadedWorkflow>.Failed failed)
        {
            throw new ShouldAssertException(string.Join(Environment.NewLine, failed.Violations.Select(v => $"{v.Code} {v.Target}: {v.Message}")));
        }

        return outcome.ShouldBeOfType<Outcome<LoadedWorkflow>.Ok>().Value;
    }

    public static IReadOnlyList<Violation> Failures(Outcome<LoadedWorkflow> outcome) =>
        outcome.ShouldBeOfType<Outcome<LoadedWorkflow>.Failed>().Violations;

    // Fails loudly if the sample drifts, so a mutation test can't pass by mutating nothing.
    public static string Mutate(string yaml, string from, string to)
    {
        yaml.ShouldContain(from);
        return yaml.Replace(from, to, StringComparison.Ordinal);
    }

    public static ItemTypeDefinition TypeOf(string name) =>
        Definition.TypeOf(new ItemTypeName(name)).ShouldBeOfType<Outcome<ItemTypeDefinition>.Ok>().Value;
}
