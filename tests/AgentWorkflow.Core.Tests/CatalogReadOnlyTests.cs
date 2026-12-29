using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `read-only: true` is how a catalog declares a command side-effect free; the default is side-effecting so a dry run skips it.
public sealed class CatalogReadOnlyTests
{
    private static Outcome<CatalogCommandSource> Parse(string readOnly) =>
        CatalogCommandSource.Parse($$"""
            commands:
              c:
                {{readOnly}}
                executable: git
            """, new HostLayout(""));

    [Fact]
    public void A_command_is_side_effecting_unless_marked_read_only()
    {
        Parse("").Value!.Specs().Single().SideEffects.ShouldBeTrue();
        Parse("read-only: false").Value!.Specs().Single().SideEffects.ShouldBeTrue();
        Parse("read-only: true").Value!.Specs().Single().SideEffects.ShouldBeFalse();
    }

    [Fact]
    public void A_non_boolean_read_only_is_refused_with_its_path()
    {
        var r = Parse("read-only: maybe");

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("commands.c.read-only");
    }

    [Fact]
    public void The_shipped_catalog_marks_checks_read_only_and_everything_that_changes_state_side_effecting()
    {
        var specs = SampleRepo.Catalog(new HostLayout("")).Specs().ToDictionary(s => s.Name);

        specs.Where(s => !s.Value.SideEffects).Select(s => s.Key).Order().ShouldBe(
            ["base-contained", "branch-exists", "build", "changed-files", "lint", "merge-refusal", "run-story-tests", "run-tests", "task-changed-files", "tree-matches", "worktree-clean"]);
        foreach (var name in new[] { "attach-branch", "merge-clean", "merge-base-in", "merge-branch", "open-worktree", "prune-worktrees", "attach-worktree", "remove-worktree", "delete-branch", "push", "push-branch", "open-pr", "pack-local", "merge-task", "prepare-task-worktree" })
            specs[name].SideEffects.ShouldBeTrue(name);
    }
}
