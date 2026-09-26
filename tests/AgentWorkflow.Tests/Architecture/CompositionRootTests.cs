using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// LayerDependencyTests allows Mcp → Infrastructure at assembly level; this narrows it to the composition root (Program.cs, Composition/).
public class CompositionRootTests
{
    private const string Mcp = "AgentWorkflow.Mcp";
    private const string Infrastructure = "AgentWorkflow.Infrastructure";
    private const string CompositionFolder = "Composition";
    private static readonly string[] CompositionRoot = ["Program.cs"];

    [Fact]
    public void Mcp_references_infrastructure_only_in_composition_root()
    {
        var offenders = SourceTree.CSharpFiles(Mcp)
            .Where(f => !IsCompositionRoot(Path.GetRelativePath(SourceTree.ProjectDir(Mcp), f)))
            .Where(f => File.ReadAllText(f).Contains(Infrastructure, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f));

        offenders.ShouldBeEmpty();
    }

    private static bool IsCompositionRoot(string relative) =>
        CompositionRoot.Contains(relative) || relative.Split(Path.DirectorySeparatorChar)[0] == CompositionFolder;

    [Fact]
    public void Mcp_has_no_global_using_of_infrastructure()
    {
        var project = File.ReadAllText(Path.Combine(SourceTree.ProjectDir(Mcp), $"{Mcp}.csproj"));

        project.ShouldNotContain($"Using Include=\"{Infrastructure}");
    }
}
