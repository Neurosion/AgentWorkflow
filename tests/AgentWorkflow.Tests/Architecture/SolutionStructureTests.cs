using System.Xml.Linq;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

public class SolutionStructureTests
{
    [Fact]
    public void Solution_lists_exactly_the_five_projects()
    {
        var projects = XDocument.Load(Path.Combine(SourceTree.Root, SourceTree.SolutionFile))
            .Descendants("Project")
            .Select(p => Path.GetFileNameWithoutExtension((string)p.Attribute("Path")!));

        projects.ShouldBe(
        [
            "AgentWorkflow.Domain",
            "AgentWorkflow.Application",
            "AgentWorkflow.Infrastructure",
            "AgentWorkflow.Mcp",
            "AgentWorkflow.Tests",
        ], ignoreOrder: true);
    }
}
