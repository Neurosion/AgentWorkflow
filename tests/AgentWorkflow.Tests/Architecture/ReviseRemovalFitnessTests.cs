using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// The revise-by-id path is gone from the engine and both workflow files; a filed child changes through its own move. The reconciler alone
// still names the legacy `revised` log entry, so stores written by the old path keep reading.
public class ReviseRemovalFitnessTests
{
    private static readonly string[] Gone =
    [
        "ReviseItemEngine", "LogNames.Revised", "ReviseChildren", "new ReviseItem(", "record ReviseItem", "OutputWriteCommands.Revise", "RevisionDraft", "ReviseScope",
    ];

    private static IEnumerable<string> Files(string folder, string pattern) =>
        Directory.EnumerateFiles(Path.Combine(SourceTree.Root, folder), pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar));

    [Fact]
    public void No_source_names_the_removed_revise_path()
    {
        var hits = Files("src", "*.cs").SelectMany(f => Gone.Where(File.ReadAllText(f).Contains).Select(g => $"{Path.GetFileName(f)}: {g}")).ToList();

        hits.ShouldBeEmpty();
    }

    [Fact]
    public void No_revise_file_is_left_in_src()
    {
        Files("src", "*.Revise.cs").ShouldBeEmpty();
        Files("src", "ReviseItemEngine.cs").ShouldBeEmpty();
    }

    [Fact]
    public void The_workflow_files_have_no_revise_key_under_children()
    {
        var samples = Path.Combine(SourceTree.Root, "samples");
        foreach (var yaml in new[] { "agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml" })
            File.ReadAllText(Path.Combine(samples, yaml)).ShouldNotContain("revise: true");
    }

    [Fact]
    public void The_legacy_revised_name_lives_in_Application_only()
    {
        var hits = Files("src", "*.cs").Where(f => File.ReadAllText(f).Contains("\"revised\"")).Select(Path.GetFileName).ToList();

        hits.ShouldBe(["EngineReconciler.cs"]);
    }
}
