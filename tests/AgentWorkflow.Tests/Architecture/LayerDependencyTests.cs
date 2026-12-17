using System.Reflection;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

public class LayerDependencyTests
{
    private const string Core = "AgentWorkflow.Core";
    private const string Stores = "AgentWorkflow.Stores";
    private const string Application = "AgentWorkflow.Application";
    private const string Composition = "AgentWorkflow.Composition";
    private const string Mcp = "AgentWorkflow.Mcp";
    private const string Cli = "AgentWorkflow.Cli";

    // Inner edges inside Core are namespace rules, see CoreNamespaceEdgeTests.
    // Composition is the only layer that references Stores (see CompositionRootTests for the source-level rule).
    [Theory]
    [InlineData(Core, new string[0])]
    [InlineData(Stores, new[] { Core })]
    [InlineData(Application, new[] { Core })]
    [InlineData(Composition, new[] { Core, Application, Stores })]
    [InlineData(Mcp, new[] { Core, Application, Composition })]
    [InlineData(Cli, new[] { Core, Application, Composition })]
    public void Layer_references_only_allowed_layers(string layer, string[] allowed)
    {
        var referenced = ProjectReferencesOf(layer);

        referenced.ShouldBeSubsetOf(allowed);
    }

    private static IEnumerable<string> ProjectReferencesOf(string assemblyName) =>
        Assembly.Load(assemblyName)
            .GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(n => n.StartsWith("AgentWorkflow.", StringComparison.Ordinal));
}
