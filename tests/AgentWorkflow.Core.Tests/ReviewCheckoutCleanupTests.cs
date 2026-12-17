using System.Diagnostics;
using Shouldly;
using YamlDotNet.RepresentationModel;
namespace AgentWorkflow.Core.Tests;

// scripts/remove-review-checkouts.ps1 and the .scratch/ rules of the committed .gitignore, on a real git repo.
public sealed class ReviewCheckoutCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "aw-rv-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "scripts", "remove-review-checkouts.ps1"))) return d.FullName;
        throw new DirectoryNotFoundException("repo root not found above the test binary");
    }

    // Copies the repo's real .gitignore and cleanup scripts into `repo` and commits them.
    internal static void CopyCleanupKit(string repo)
    {
        var source = RepoRoot();
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        File.Copy(Path.Combine(source, ".gitignore"), Path.Combine(repo, ".gitignore"), overwrite: true);
        foreach (var script in new[] { "remove-review-checkouts.ps1", "clean-merged-worktrees.ps1" })
            File.Copy(Path.Combine(source, "scripts", script), Path.Combine(repo, "scripts", script), overwrite: true);
        Run("git", repo, "add", "-A");
        Run("git", repo, "commit", "-q", "-m", "kit");
    }

    internal static (int Exit, string Out, string Err) Run(string exe, string dir, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output.Trim(), error.Trim());
    }

    private string Repo => Path.Combine(_root, "repo");

    private string Checkout(string name) => Path.Combine(Repo, "agents", "worktrees", name);

    private void Init()
    {
        Directory.CreateDirectory(Repo);
        Run("git", Repo, "init", "-q", "-b", "main").Exit.ShouldBe(0);
        Run("git", Repo, "config", "user.name", "t");
        Run("git", Repo, "config", "user.email", "t@example.com");
        Run("git", Repo, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "readme");
        Run("git", Repo, "add", "-A");
        Run("git", Repo, "commit", "-q", "-m", "init");
        CopyCleanupKit(Repo);
    }

    private void AddCheckout(string name) =>
        Run("git", Repo, "worktree", "add", "-q", "--detach", Checkout(name), "HEAD").Exit.ShouldBe(0);

    private (int Exit, string Out, string Err) Remove(string id) =>
        Run("pwsh", Repo, "-NoProfile", "-NonInteractive", "-File", Path.Combine(Repo, "scripts", "remove-review-checkouts.ps1"), "-Repo", Repo, "-Id", id);

    [Fact]
    public void The_committed_gitignore_ignores_scratch_and_keeps_it_out_of_status()
    {
        Init();
        AddCheckout("rv-T-1");
        Directory.CreateDirectory(Path.Combine(Checkout("rv-T-1"), ".scratch"));
        File.WriteAllText(Path.Combine(Checkout("rv-T-1"), ".scratch", "x.txt"), "x");

        Run("git", Checkout("rv-T-1"), "status", "--porcelain").Out.ShouldBeEmpty();
        Run("git", Checkout("rv-T-1"), "diff", "--stat").Out.ShouldBeEmpty();
    }

    [Fact]
    public void A_clean_review_checkout_is_removed_even_with_scratch_inside()
    {
        Init();
        AddCheckout("rv-T-1");
        AddCheckout("rv-T-1.child");
        AddCheckout("rv-T-2");
        Directory.CreateDirectory(Path.Combine(Checkout("rv-T-1"), ".scratch"));
        File.WriteAllText(Path.Combine(Checkout("rv-T-1"), ".scratch", "x.txt"), "x");

        var result = Remove("T-1");

        result.Exit.ShouldBe(0, result.Err);
        Directory.Exists(Checkout("rv-T-1")).ShouldBeFalse();
        Directory.Exists(Checkout("rv-T-1.child")).ShouldBeFalse();
        Directory.Exists(Checkout("rv-T-2")).ShouldBeTrue("another item's checkout is untouched");
    }

    [Fact]
    public void A_dirty_review_checkout_is_kept_and_named_on_stderr()
    {
        Init();
        AddCheckout("rv-T-1");
        File.WriteAllText(Path.Combine(Checkout("rv-T-1"), "stray.txt"), "x");

        var result = Remove("T-1");

        result.Exit.ShouldBe(1);
        result.Err.ShouldContain("kept agents/worktrees/rv-T-1 for T-1: uncommitted changes");
        Directory.Exists(Checkout("rv-T-1")).ShouldBeTrue();
    }

    [Fact]
    public void No_review_checkout_is_a_clean_exit()
    {
        Init();

        Remove("T-9").Exit.ShouldBe(0);
    }

    [Fact]
    public void Task_worktree_cleanup_treats_scratch_as_disposable_output()
    {
        Init();
        Run("git", Repo, "worktree", "add", "-q", "-b", "task/S-1.a", Checkout("S-1.a")).Exit.ShouldBe(0);
        Directory.CreateDirectory(Path.Combine(Checkout("S-1.a"), ".scratch"));
        File.WriteAllText(Path.Combine(Checkout("S-1.a"), ".scratch", "x.txt"), "x");

        var result = Run("pwsh", Repo, "-NoProfile", "-NonInteractive", "-File", Path.Combine(Repo, "scripts", "clean-merged-worktrees.ps1"), "-Id", "S-1.", "-Apply");

        result.Exit.ShouldBe(0, result.Out + result.Err);
        Directory.Exists(Checkout("S-1.a")).ShouldBeFalse(result.Out);
    }

    private const string ChangedFilesRange = "refs/heads/main...HEAD";

    private string TaskWorktreeWithScratch()
    {
        Run("git", Repo, "worktree", "add", "-q", "-b", "task/S-1.a", Checkout("S-1.a")).Exit.ShouldBe(0);
        var wt = Checkout("S-1.a");
        Directory.CreateDirectory(Path.Combine(wt, ".scratch"));
        File.WriteAllText(Path.Combine(wt, ".scratch", "x.txt"), "x");
        File.WriteAllText(Path.Combine(wt, "real.txt"), "real");
        Run("git", wt, "add", "-A").Exit.ShouldBe(0);
        Run("git", wt, "commit", "-q", "-m", "work").Exit.ShouldBe(0);
        return wt;
    }

    private static string ChangedFiles(string wt) =>
        Run("git", wt, "-c", "core.quotepath=off", "diff", "--name-only", "--no-renames", ChangedFilesRange, "--").Out;

    [Fact]
    public void Changed_files_of_a_task_branch_never_list_scratch_paths()
    {
        Init();

        var wt = TaskWorktreeWithScratch();

        ChangedFiles(wt).ShouldBe("real.txt", "only in-scope paths reach scope-offenders");
        Run("git", wt, "status", "--porcelain").Out.ShouldBeEmpty();
    }

    [Fact]
    public void Without_the_scratch_ignore_line_scratch_files_leak_into_the_changed_files()
    {
        Init();
        var ignore = Path.Combine(Repo, ".gitignore");
        File.WriteAllLines(ignore, File.ReadAllLines(ignore).Where(l => l.Trim() != ".scratch/"));
        Run("git", Repo, "commit", "-q", "-am", "drop scratch ignore").Exit.ShouldBe(0);

        var wt = TaskWorktreeWithScratch();

        ChangedFiles(wt).ShouldContain(".scratch/x.txt");
    }

    [Fact]
    public void A_dirty_task_worktree_is_kept_and_named_on_stderr_with_exit_1_under_apply()
    {
        Init();
        Run("git", Repo, "worktree", "add", "-q", "-b", "task/S-1.a", Checkout("S-1.a")).Exit.ShouldBe(0);
        File.WriteAllText(Path.Combine(Checkout("S-1.a"), "README.md"), "edited");

        var result = CleanTasks("S-1.", apply: true);

        result.Exit.ShouldBe(1, result.Out);
        result.Err.ShouldContain("SKIP S-1.a (uncommitted changes)");
        Directory.Exists(Checkout("S-1.a")).ShouldBeTrue();
    }

    [Fact]
    public void A_dry_run_removes_nothing_and_exits_0_even_with_a_dirty_task_worktree()
    {
        Init();
        Run("git", Repo, "worktree", "add", "-q", "-b", "task/S-1.a", Checkout("S-1.a")).Exit.ShouldBe(0);
        File.WriteAllText(Path.Combine(Checkout("S-1.a"), "README.md"), "edited");

        var result = CleanTasks("S-1.", apply: false);

        result.Exit.ShouldBe(0, result.Err);
        Directory.Exists(Checkout("S-1.a")).ShouldBeTrue();
    }

    [Fact]
    public void Task_worktree_cleanup_treats_bin_and_obj_as_disposable_and_leaves_a_look_alike()
    {
        Init();
        Run("git", Repo, "worktree", "add", "-q", "-b", "task/S-1.a", Checkout("S-1.a")).Exit.ShouldBe(0);
        Run("git", Repo, "worktree", "add", "-q", "-b", "task/S-10.x", Checkout("S-10.x")).Exit.ShouldBe(0);
        foreach (var dir in new[] { "bin", "obj" })
        {
            Directory.CreateDirectory(Path.Combine(Checkout("S-1.a"), dir));
            File.WriteAllText(Path.Combine(Checkout("S-1.a"), dir, "x.txt"), "x");
        }

        var result = CleanTasks("S-1.", apply: true);

        result.Exit.ShouldBe(0, result.Out + result.Err);
        Directory.Exists(Checkout("S-1.a")).ShouldBeFalse();
        Directory.Exists(Checkout("S-10.x")).ShouldBeTrue();
    }

    private (int Exit, string Out, string Err) CleanTasks(string id, bool apply) =>
        apply
            ? Run("pwsh", Repo, "-NoProfile", "-NonInteractive", "-File", Path.Combine(Repo, "scripts", "clean-merged-worktrees.ps1"), "-Id", id, "-Apply")
            : Run("pwsh", Repo, "-NoProfile", "-NonInteractive", "-File", Path.Combine(Repo, "scripts", "clean-merged-worktrees.ps1"), "-Id", id);

    [Theory]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public void An_id_with_path_parts_is_refused_and_nothing_is_removed(string id)
    {
        Init();
        AddCheckout("rv-T-1");

        var result = Remove(id);

        result.Exit.ShouldBe(1);
        Directory.Exists(Checkout("rv-T-1")).ShouldBeTrue();
    }

    [Fact]
    public void An_id_that_is_a_prefix_of_another_id_does_not_match_it_and_a_second_run_changes_nothing()
    {
        Init();
        AddCheckout("rv-T-1");
        AddCheckout("rv-T-12");

        Remove("T-1").Exit.ShouldBe(0);
        var second = Remove("T-1");

        second.Exit.ShouldBe(0, second.Err);
        Directory.Exists(Checkout("rv-T-1")).ShouldBeFalse();
        Directory.Exists(Checkout("rv-T-12")).ShouldBeTrue("rv-T-12 is not a checkout of T-1");
    }

    public static TheoryData<string, string, string> ReviewTransitions() => new()
    {
        { "task", "in-review", "approved" },
        { "task", "in-review", "changes-requested" },
        { "code-review", "pending", "approved" },
        { "code-review", "pending", "changes-requested" },
        { "security-review", "pending", "approved" },
        { "security-review", "pending", "changes-requested" },
    };

    [Theory]
    [MemberData(nameof(ReviewTransitions))]
    public void Every_review_transition_removes_the_review_checkouts_afterwards(string type, string state, string trigger)
    {
        foreach (var file in new[] { "agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml" })
        {
            var stream = new YamlStream();
            using var reader = new StringReader(File.ReadAllText(Path.Combine(RepoRoot(), "samples", file)));
            stream.Load(reader);
            var node = (YamlNode)stream.Documents[0].RootNode;
            foreach (var key in new[] { "types", type, "states", state, "actions", trigger, "after" })
                node = ((YamlMappingNode)node).Children[new YamlScalarNode(key)];

            ((YamlSequenceNode)node).Children.Select(c => ((YamlScalarNode)c).Value).ShouldContain("remove-review-checkouts", $"{file} {type}/{state}/{trigger}");
        }
    }
}
