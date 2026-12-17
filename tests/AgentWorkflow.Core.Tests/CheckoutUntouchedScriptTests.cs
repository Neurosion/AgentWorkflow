using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// scripts/check-checkout-untouched.ps1 against throwaway repos under Path.GetTempPath(); the repo path is always passed explicitly.
public sealed class CheckoutUntouchedScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aw-cu-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private static string Script()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "scripts", "check-checkout-untouched.ps1");
            if (File.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("scripts/check-checkout-untouched.ps1 not found above the test binary");
    }

    private static (int Exit, string Out, string Err) Run(string exe, string dir, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var outputTask = p.StandardOutput.ReadToEndAsync();
        var errorTask = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        var output = outputTask.Result;
        var error = errorTask.Result;
        return (p.ExitCode, output.Trim(), error.Trim());
    }

    private static void Git(string repo, params string[] args)
    {
        var result = Run("git", repo, ["-c", "user.name=aw-test", "-c", "user.email=aw-test@example.invalid", "-c", "commit.gpgsign=false", .. args]);
        result.Exit.ShouldBe(0, result.Err);
    }

    private string MakeRepo(string name = "repo")
    {
        var repo = Path.Combine(_root, name);
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "commit", "-q", "--allow-empty", "-m", "init");
        return repo;
    }

    // Path as git lists it: git stores a worktree by its realpath (8.3 names expanded, symlinks resolved), not the path it was given.
    private static string GitPath(string worktree) => Run("git", worktree, "rev-parse", "--show-toplevel").Out;

    private string StatePath(string name = "state.txt") => Path.Combine(_root, "state", name);

    private static (int Exit, string Out, string Err) Script(string repo, string state, string mode) =>
        Run("pwsh", repo, "-NoProfile", "-NonInteractive", "-File", Script(), "-Repo", repo, "-State", state, "-Mode", mode);

    private (int Exit, string Out, string Err) Record(string repo, string? state = null) => Script(repo, state ?? StatePath(), "Record");

    private (int Exit, string Out, string Err) Compare(string repo, string? state = null) => Script(repo, state ?? StatePath(), "Compare");

    [Fact]
    public void Nothing_changed_compares_equal()
    {
        var repo = MakeRepo();
        Record(repo).Exit.ShouldBe(0);

        var result = Compare(repo);

        result.Exit.ShouldBe(0, result.Out + result.Err);
        result.Out.ShouldBeEmpty();
    }

    [Fact]
    public void An_added_branch_is_reported_by_name()
    {
        var repo = MakeRepo();
        Record(repo).Exit.ShouldBe(0);
        Git(repo, "branch", "feature/x");

        var result = Compare(repo);

        result.Exit.ShouldBe(1);
        result.Out.ShouldStartWith("added: refs/heads/feature/x ");
        result.Out.Split('\n').Length.ShouldBe(1);
    }

    [Fact]
    public void A_deleted_branch_is_reported_by_name()
    {
        var repo = MakeRepo();
        Git(repo, "branch", "feature/x");
        Record(repo).Exit.ShouldBe(0);
        Git(repo, "branch", "-D", "feature/x");

        var result = Compare(repo);

        result.Exit.ShouldBe(1);
        result.Out.ShouldStartWith("removed: refs/heads/feature/x ");
        result.Out.Split('\n').Length.ShouldBe(1);
    }

    [Fact]
    public void A_moved_branch_is_reported_as_changed_with_both_shas()
    {
        var repo = MakeRepo();
        var before = Run("git", repo, "rev-parse", "HEAD").Out;
        Record(repo).Exit.ShouldBe(0);
        Git(repo, "commit", "-q", "--allow-empty", "-m", "second");
        var after = Run("git", repo, "rev-parse", "HEAD").Out;

        var result = Compare(repo);

        result.Exit.ShouldBe(1);
        result.Out.ShouldContain($"changed: refs/heads/main {before} -> {after}");
    }

    [Fact]
    public void An_added_and_a_removed_worktree_are_reported_with_their_path()
    {
        var repo = MakeRepo();
        var kept = Path.Combine(_root, "kept wt");
        Git(repo, "worktree", "add", "-q", "--detach", kept, "HEAD");
        var keptListed = GitPath(kept);
        Record(repo).Exit.ShouldBe(0);
        var added = Path.Combine(_root, "added-wt");
        Git(repo, "worktree", "add", "-q", "--detach", added, "HEAD");
        var addedListed = GitPath(added);

        var addResult = Compare(repo);

        addResult.Exit.ShouldBe(1);
        addResult.Out.ShouldContain("added: worktree " + addedListed);

        Git(repo, "worktree", "remove", "--force", added);
        Compare(repo).Exit.ShouldBe(0);
        Git(repo, "worktree", "remove", "--force", kept);

        var removeResult = Compare(repo);

        removeResult.Exit.ShouldBe(1);
        removeResult.Out.ShouldContain("removed: worktree " + keptListed);
    }

    [Fact]
    public void A_stale_registration_is_recorded_and_its_pruning_is_a_change()
    {
        var repo = MakeRepo();
        var stale = Path.Combine(_root, "stale-wt");
        Git(repo, "worktree", "add", "-q", "--detach", stale, "HEAD");
        var staleListed = GitPath(stale);
        Directory.Delete(stale, recursive: true);
        Record(repo).Exit.ShouldBe(0);
        File.ReadAllText(StatePath()).ShouldContain(staleListed);

        Compare(repo).Exit.ShouldBe(0);
        Git(repo, "worktree", "prune");
        var result = Compare(repo);

        result.Exit.ShouldBe(1);
        result.Out.ShouldContain("removed: worktree " + staleListed);
    }

    [Fact]
    public void A_missing_state_file_never_passes()
    {
        var repo = MakeRepo();

        var result = Compare(repo, Path.Combine(_root, "absent.txt"));

        result.Exit.ShouldBe(2);
        result.Err.ShouldContain("state file not found");
    }

    [Fact]
    public void An_invalid_mode_never_passes()
    {
        var repo = MakeRepo();

        var result = Script(repo, StatePath(), "Explode");

        result.Exit.ShouldNotBe(0);
        result.Err.ShouldContain("Mode");
    }

    [Fact]
    public void Paths_with_spaces_work()
    {
        var repo = MakeRepo("repo with space");
        var state = Path.Combine(_root, "state dir", "the state.txt");

        Record(repo, state).Exit.ShouldBe(0);

        Compare(repo, state).Exit.ShouldBe(0);
    }

    [Fact]
    public void Recording_twice_gives_identical_files()
    {
        var repo = MakeRepo();
        Git(repo, "branch", "b");
        Git(repo, "worktree", "add", "-q", "--detach", Path.Combine(_root, "wt"), "HEAD");

        Record(repo, StatePath("one.txt")).Exit.ShouldBe(0);
        Record(repo, StatePath("two.txt")).Exit.ShouldBe(0);

        File.ReadAllBytes(StatePath("two.txt")).ShouldBe(File.ReadAllBytes(StatePath("one.txt")));
    }
}
