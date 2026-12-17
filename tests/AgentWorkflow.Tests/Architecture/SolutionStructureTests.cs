using System.Xml.Linq;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

public class SolutionStructureTests
{
    // The solution holds exactly these projects.
    [Fact]
    public void Solution_lists_exactly_the_target_projects()
    {
        var projects = XDocument.Load(Path.Combine(SourceTree.Root, SourceTree.SolutionFile))
            .Descendants("Project")
            .Select(p => Path.GetFileNameWithoutExtension((string)p.Attribute("Path")!));

        projects.ShouldBe(
        [
            "AgentWorkflow.Core",
            "AgentWorkflow.Stores",
            "AgentWorkflow.Application",
            "AgentWorkflow.Composition",
            "AgentWorkflow.Mcp",
            "AgentWorkflow.Cli",
            "AgentWorkflow.Tests",
            "AgentWorkflow.Core.Tests",
            "AgentWorkflow.Stores.Tests",
            "ProbeTool",
            "AgentWorkflow.LegacyNotes",
            "AgentWorkflow.LegacyNotes.Tests",
            "AgentWorkflow.Bench",
            "AgentWorkflow.Stores.ConcurrencyWorker",
        ], ignoreOrder: true);
    }
}
