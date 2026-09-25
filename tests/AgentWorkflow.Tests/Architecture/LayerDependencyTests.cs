using System.Reflection;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

public class LayerDependencyTests
{
    private const string Domain = "AgentWorkflow.Domain";
    private const string Application = "AgentWorkflow.Application";
    private const string Infrastructure = "AgentWorkflow.Infrastructure";
    private const string Mcp = "AgentWorkflow.Mcp";

    // Mcp references Infrastructure only as composition root (DI registration).
    [Theory]
    [InlineData(Domain, new string[0])]
    [InlineData(Application, new[] { Domain })]
    [InlineData(Infrastructure, new[] { Domain, Application })]
    [InlineData(Mcp, new[] { Domain, Application, Infrastructure })]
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
