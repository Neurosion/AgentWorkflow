using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// LayerDependencyTests pins the assembly edges; this pins the source: only the Composition project names Stores.
public class CompositionRootTests
{
    private const string Stores = "AgentWorkflow.Stores";
    private const string Composition = "AgentWorkflow.Composition";

    // Every src project except Stores itself and the one composition project.
    public static TheoryData<string> NonComposing() => new(
        Directory.EnumerateDirectories(Path.Combine(SourceTree.Root, "src"))
            .Select(Path.GetFileName)
            .Cast<string>()
            .Where(p => p is not Stores and not Composition)
            .Order(StringComparer.Ordinal));

    [Fact]
    public void The_scan_covers_the_interface_and_application_projects() =>
        NonComposing().Select(r => r.Data).ShouldBe(["AgentWorkflow.Application", "AgentWorkflow.Cli", "AgentWorkflow.Core", "AgentWorkflow.Mcp"], ignoreOrder: true);

    // Stores is the adapter project; Composition wires it and no other project's source may name it.
    [Theory]
    [MemberData(nameof(NonComposing))]
    public void Only_the_composition_project_names_stores_in_source(string project)
    {
        var offenders = SourceTree.CSharpFiles(project)
            .Where(f => File.ReadAllText(f).Contains(Stores, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f));

        offenders.ShouldBeEmpty();
    }

    // No project file but Composition's names Stores: no project reference, no global using.
    [Theory]
    [MemberData(nameof(NonComposing))]
    public void Only_the_composition_project_file_names_stores(string project)
    {
        var file = File.ReadAllText(Path.Combine(SourceTree.ProjectDir(project), $"{project}.csproj"));

        file.ShouldNotContain(Stores);
    }

    [Fact]
    public void The_composition_project_references_stores()
    {
        var file = File.ReadAllText(Path.Combine(SourceTree.ProjectDir(Composition), $"{Composition}.csproj"));

        file.ShouldContain($@"..\{Stores}\{Stores}.csproj");
        file.ShouldNotContain($"Using Include=\"{Stores}");
    }
}
