using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Mcp.Cli;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Cli;

public sealed class RepoFileTests : IDisposable
{
    private readonly TempRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    private static string Allowed(string cwd, string path) =>
        RepoFile.Relativize(cwd, path).ShouldBeOfType<Outcome<string>.Ok>().Value;

    private static void Outside(string cwd, string path) =>
        RepoFile.Relativize(cwd, path).ShouldBeOfType<Outcome<string>.Failed>()
            .Violations.ShouldAllBe(v => v.Code == ViolationCode.PathOutsideRoot);

    // TP-134
    [Fact]
    public void Relative_path_resolves_against_cwd()
    {
        Allowed(_repo.Root, "src/A/x.cs").ShouldBe("src/A/x.cs");
        Allowed(_repo.In("src"), "A/x.cs").ShouldBe("src/A/x.cs");
    }

    [Fact]
    public void Absolute_path_inside_root_is_relativized()
    {
        Allowed(_repo.Root, _repo.In("src", "A", "x.cs")).ShouldBe("src/A/x.cs");
    }

    [Fact]
    public void Absolute_or_relative_path_outside_root_is_blocked()
    {
        Outside(_repo.Root, Path.Combine(_repo.Outside, "secret.cs"));
        Outside(_repo.Root, "../outside/secret.cs");
        Outside(_repo.In("src"), "../../outside/secret.cs");
    }

    // TP-131
    [Fact]
    public void Worktree_git_file_marks_the_root()
    {
        using var worktree = new TempRepo(worktree: true);

        Allowed(worktree.In("src", "A"), "x.cs").ShouldBe("src/A/x.cs");
    }

    [Fact]
    public void No_git_ancestor_is_blocked()
    {
        Outside(_repo.Outside, "secret.cs");
    }

    [Fact]
    public void Nested_repo_uses_the_nearest_git()
    {
        Directory.CreateDirectory(_repo.In("src", ".git"));

        Allowed(_repo.In("src"), "A/x.cs").ShouldBe("A/x.cs");
    }

    [Fact]
    public void Symlinked_cwd_relativizes_against_its_realpath()
    {
        var link = Path.Combine(_repo.Base, "cwd-link");
        _repo.Link(link, _repo.In("src"), directory: true);

        Allowed(link, "A/x.cs").ShouldBe("src/A/x.cs");
    }

    // TP-132
    [Fact]
    public void Symlinked_file_leaving_the_repo_is_blocked()
    {
        _repo.Link(_repo.In("src", "A", "leak.cs"), Path.Combine(_repo.Outside, "secret.cs"), directory: false);

        Outside(_repo.Root, "src/A/leak.cs");
    }

    [Fact]
    public void Symlinked_dir_leaving_the_repo_is_blocked()
    {
        _repo.Link(_repo.In("src", "out"), _repo.Outside, directory: true);

        Outside(_repo.Root, "src/out/secret.cs");
    }

    [Fact]
    public void In_repo_symlink_is_checked_at_its_real_target()
    {
        Directory.CreateDirectory(_repo.In("docs"));
        _repo.Link(_repo.In("src", "A", "alias.md"), _repo.In("docs", "real.md"), directory: false);

        Allowed(_repo.Root, "src/A/alias.md").ShouldBe("docs/real.md");
    }

    [Fact]
    public void Link_chains_are_followed()
    {
        _repo.Link(_repo.In("src", "hop2"), Path.Combine(_repo.Outside, "secret.cs"), directory: false);
        _repo.Link(_repo.In("src", "hop1"), "hop2", directory: false);

        Outside(_repo.Root, "src/hop1");
    }

    [Fact]
    public void Dot_dot_after_a_symlinked_dir_leaves_its_target()
    {
        Directory.CreateDirectory(Path.Combine(_repo.Outside, "deep"));
        _repo.Link(_repo.In("src", "d"), Path.Combine(_repo.Outside, "deep"), directory: true);

        Outside(_repo.Root, "src/d/../secret.cs");
    }

    // TP-133
    [Fact]
    public void Existing_components_take_their_on_disk_casing()
    {
        if (!Path.Exists(_repo.In("SRC", "a", "X.CS")))
        {
            Assert.Skip("Temp file system is case-sensitive: a differently cased path names no existing entry.");
        }

        Allowed(_repo.Root, "SRC/a/X.CS").ShouldBe("src/A/x.cs");
        Allowed(_repo.Root, "SRC/a/New/y.cs").ShouldBe("src/A/New/y.cs");
    }

    [Fact]
    public void Missing_components_keep_the_callers_casing()
    {
        Allowed(_repo.Root, "src/A/New/Dir/y.CS").ShouldBe("src/A/New/Dir/y.CS");
        Allowed(_repo.Root, "Docs/X.md").ShouldBe("Docs/X.md");
    }

    [Fact]
    public void New_file_and_new_nested_dirs_resolve_through_the_deepest_existing_ancestor()
    {
        Allowed(_repo.Root, "src/A/new.cs").ShouldBe("src/A/new.cs");
        Allowed(_repo.Root, "src/A/b/c/new.cs").ShouldBe("src/A/b/c/new.cs");
    }

    [Fact]
    public void New_file_under_a_symlinked_dir_pointing_outside_is_blocked()
    {
        _repo.Link(_repo.In("src", "out"), _repo.Outside, directory: true);

        Outside(_repo.Root, "src/out/new/dir/file.cs");
    }

    // TP-128
    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("/")]
    [InlineData("src/A/")]
    [InlineData("src/A/x\0.cs")]
    [InlineData("src")]
    public void Empty_directory_or_nul_paths_are_blocked(string path)
    {
        RepoFile.Relativize(_repo.Root, path).ShouldBeOfType<Outcome<string>.Failed>();
    }
}
