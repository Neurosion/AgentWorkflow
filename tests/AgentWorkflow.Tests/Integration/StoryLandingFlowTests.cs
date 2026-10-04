using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Integration;

// Reviewed sample: landing a story is a server-run merge-branch, and the catalog's merge record closes it.
public sealed class StoryLandingFlowTests
{
    private const string Id = "AW-ST-1";

    private static async Task<CommandPipeline> Merging()
    {
        var p = new CommandPipeline(Path.Combine(SampleDir, "kanban.reviewed.workflow.yaml")).Watch(Id);
        p.Vault.Add(Id, Notes.Typed("story", "merging"));
        await p.Claim("dev", "d1");
        return p;
    }

    private static string[] MergeArgs(CommandPipeline p) => ["-C", p.RepoRoot, "merge", "--no-ff", "--no-edit", $"agents/worktrees/{Id}"];

    [Fact]
    public async Task Landing_merges_the_story_branch_into_the_repo_root_and_records_the_merge()
    {
        await using var p = await Merging();
        p.Runner.Calls.Clear();

        await Pipeline.Ok(p.Submit("dev", "d1", Id, "landed"));

        p.Runner.Names.ShouldBe(["merge-branch"]);
        p.Runner.Calls[0].Invocation.Args.ShouldBe(MergeArgs(p));
        p.Runner.Calls[0].State.ShouldBe("merging");
        var stored = await p.Stored(Id);
        stored.State.Value.ShouldBe("done");
        var merge = stored.Activities.Where(a => a.Kind.Value == "merge").ShouldHaveSingleItem();
        merge.Outcome.ToString().ToLowerInvariant().ShouldContain("clean");
    }

    [Fact]
    public async Task A_failed_merge_rejects_the_submit_and_a_retry_lands_with_one_merge_record()
    {
        await using var p = await Merging();
        p.Runner.Calls.Clear();
        p.Runner.Exit("merge-branch", 1);
        var before = p.Vault.Markdown(Id);

        (await p.Errors(p.Submit("dev", "d1", Id, "landed"))).ShouldContain("command-failed");

        (await p.Stored(Id)).State.Value.ShouldBe("merging");
        p.Vault.Markdown(Id).ShouldBe(before);

        p.Runner.Exit("merge-branch", 0);
        await Pipeline.Ok(p.Submit("dev", "d1", Id, "landed"));

        p.Runner.Names.ShouldBe(["merge-branch", "merge-branch"]);
        p.Runner.Calls.ShouldAllBe(c => c.Invocation.Args.SequenceEqual(MergeArgs(p)));
        var stored = await p.Stored(Id);
        stored.State.Value.ShouldBe("done");
        stored.Activities.Count(a => a.Kind.Value == "merge").ShouldBe(1);
    }
}
