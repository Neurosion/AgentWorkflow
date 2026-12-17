using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Tests;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Architecture;
using Shouldly;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Samples;

// samples/starter.commands.yaml is the catalog `aw setup` writes beside a preset: a subset of samples/commands.yaml, entry for entry.
public sealed class StarterCatalogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-starter").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Samples => Path.Combine(SourceTree.Root, "samples");

    private static Dictionary<string, string> Entries(string file)
    {
        var stream = new YamlStream();
        using (var reader = new StringReader(File.ReadAllText(Path.Combine(Samples, file)))) stream.Load(reader);
        var commands = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["commands"];
        return commands.Children.ToDictionary(kv => ((YamlScalarNode)kv.Key).Value!, kv => Render(kv.Value));
    }

    private static string Render(YamlNode node) => node switch
    {
        YamlMappingNode map => "{" + string.Join(",", map.Children.Select(kv => $"{Render(kv.Key)}:{Render(kv.Value)}")) + "}",
        YamlSequenceNode list => "[" + string.Join(",", list.Children.Select(Render)) + "]",
        _ => $"'{((YamlScalarNode)node).Value}'",
    };

    [Fact]
    public void The_starter_catalog_holds_exactly_the_check_and_git_commands_of_the_sample_catalog()
    {
        var starter = Entries("starter.commands.yaml");
        var sample = Entries("commands.yaml");

        starter.Keys.ShouldBe(
            ["lint", "build", "run-tests", "changed-files", "worktree-clean", "open-worktree", "branch-exists", "prune-worktrees", "attach-worktree", "remove-worktree", "delete-branch", "merge-branch"],
            ignoreOrder: true);
        foreach (var (name, entry) in starter) entry.ShouldBe(sample[name], name);
    }

    [Fact]
    public void A_quick_path_workflow_without_a_catalog_is_refused_naming_a_veto_command()
    {
        var store = new FileStateStore(Path.Combine(_dir, "items"));

        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(Samples, "agentworkflow.workflow.yaml"), catalog: null, workflowId: "default");

        built.IsOk.ShouldBeFalse();
        built.Violation!.Code.ShouldBe("invalid-value");
        built.Violation.Message.ShouldContain("'run-tests' is not one");
    }
}
