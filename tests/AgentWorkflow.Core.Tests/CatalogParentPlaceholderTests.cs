using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `{item.parent.branch}` and `{item.parent.worktree}`: the branch and tree of the item's parent, which a child task shares.
public sealed class CatalogParentPlaceholderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private const string Catalog = """
        commands:
          parent-branch:
            executable: {name: git, args: [check-ref-format, --branch, "{item.parent.branch}"]}
          own-branch:
            executable: {name: git, args: [check-ref-format, --branch, "{branch}"]}
          parent-tree:
            executable: {name: git, args: [-C, "{item.parent.worktree}", rev-parse, --show-toplevel]}
        """;

    private static string Repo()
    {
        var root = Directory.CreateTempSubdirectory("parent-placeholder").FullName;
        var tree = Path.Combine(root, "wt-S-1");
        Directory.CreateDirectory(tree);
        var psi = new ProcessStartInfo("git") { WorkingDirectory = tree, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("init");
        psi.ArgumentList.Add("-q");
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        p.ExitCode.ShouldBe(0);
        return root;
    }

    private static async Task<Outcome<CommandResult>> Run(string command, ItemSnapshot item, string root)
    {
        var source = CatalogCommandSource.Parse(Catalog, new HostLayout(root, "task/{id}", "wt-{id}"));
        source.IsOk.ShouldBeTrue(source.Violation?.Message);
        var spec = source.Value!.Specs().Single(s => s.Name == command);
        return await spec.Run(new CommandContext(item, "dev", new Dictionary<string, object?>(), new Buf()), Ct);
    }

    private static ItemSnapshot Task(string id, string? parent) =>
        new(id, "open", parent is null ? [] : new Dictionary<string, object?> { [HierarchyFields.Parent] = parent }, 0);

    [Fact]
    public async Task The_branch_of_the_parent_not_the_item()
    {
        var r = await Run("parent-branch", Task("S-1.2", "S-1"), Repo());

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Value.ShouldBe("task/S-1");
    }

    [Fact]
    public async Task The_worktree_of_the_parent_not_the_item()
    {
        var root = Repo();

        var r = await Run("parent-tree", Task("S-1.2", "S-1"), root);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        Path.GetFileName((string)r.Value!.Value!).ShouldBe("wt-S-1");
    }

    [Fact]
    public async Task The_own_forms_still_use_the_item_id()
    {
        var r = await Run("own-branch", Task("S-1.2", "S-1"), Repo());

        r.Value!.Value.ShouldBe("task/S-1.2");
    }

    [Theory]
    [InlineData("parent-branch", "{item.parent.branch}")]
    [InlineData("parent-tree", "{item.parent.worktree}")]
    public async Task An_item_with_no_parent_fails_naming_the_placeholder(string command, string placeholder)
    {
        var r = await Run(command, Task("S-1", null), Repo());

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain(placeholder);
    }

    [Fact]
    public void The_parent_forms_are_known_placeholders_at_load()
    {
        CatalogCommandSource.UnknownVariable("{item.parent.branch} {item.parent.worktree}").ShouldBeNull();
        CatalogCommandSource.UnknownVariable("{item.parent.parent}").ShouldBe("item.parent.parent");
    }
}
