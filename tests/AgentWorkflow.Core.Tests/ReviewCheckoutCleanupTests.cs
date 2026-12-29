using System.Diagnostics;
using System.Text.Json;
using Shouldly;
using YamlDotNet.RepresentationModel;
namespace AgentWorkflow.Core.Tests;

// scripts/remove-review-checkouts.ps1 and the .scratch/ rules of the committed .gitignore, on a real git repo.
public sealed class ReviewCheckoutCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "aw-rv-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => DeleteTestRoot(_root);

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
        CopyKitFile(Path.Combine(source, ".gitignore"), Path.Combine(repo, ".gitignore"));
        foreach (var script in new[] { "remove-review-checkouts.ps1", "clean-merged-worktrees.ps1", "cleanup-flags.ps1", "git-merged.ps1" })
            CopyKitFile(Path.Combine(source, "scripts", script), Path.Combine(repo, "scripts", script));
        Run("git", repo, "add", "-A");
        Run("git", repo, "commit", "-q", "-m", "kit");
    }

    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockAttempts = 5;

    // An unidentified outside process can briefly hold a file of the kit open without sharing it (22f40903~1).
    // Only that sharing violation is tolerated; the last attempt and every other failure throw.
    internal static void TolerateShareLock(string what, Action operation, Action<string>? log = null)
    {
        log ??= line => TestContext.Current.TestOutputHelper?.WriteLine(line);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                operation();
                return;
            }
            catch (IOException e) when (e.HResult == SharingViolation && attempt < LockAttempts)
            {
                log($"{what} tolerated share lock, attempt {attempt} of {LockAttempts}: {e.Message}");
                Thread.Sleep(100);
            }
        }
    }

    internal static void CopyKitFile(string source, string dest, Action<string>? log = null) =>
        TolerateShareLock("kit copy", () => File.Copy(source, dest, overwrite: true), log);

    internal static void DeleteTestRoot(string root, Action<string>? log = null) =>
        TolerateShareLock("test root delete", () =>
        {
            if (!Directory.Exists(root)) return;
            // Git marks object files read-only on Windows.
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }, log);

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

    private (string Source, string Dest) KitFile()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "source.ps1");
        File.WriteAllText(source, "kit");
        return (source, Path.Combine(_root, "dest.ps1"));
    }

    private static FileStream HoldOpen(string path)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "share locks raise 0x80070020 on Windows only");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    [Fact]
    public void A_briefly_held_kit_file_is_copied_after_the_tolerated_attempt()
    {
        var (source, dest) = KitFile();
        using var holder = HoldOpen(source);
        var lines = new List<string>();

        CopyKitFile(source, dest, line => { lines.Add(line); holder.Dispose(); });

        File.ReadAllText(dest).ShouldBe("kit");
        lines.ShouldHaveSingleItem().ShouldStartWith("kit copy tolerated share lock, attempt 1 of 5: ");
    }

    [Fact]
    public void A_kit_file_held_throughout_throws_on_the_fifth_attempt()
    {
        var (source, dest) = KitFile();
        using var holder = HoldOpen(source);
        var elapsed = Stopwatch.StartNew();

        var error = Should.Throw<IOException>(() => CopyKitFile(source, dest));

        error.HResult.ShouldBe(SharingViolation);
        // Four 100 ms waits, less timer granularity.
        elapsed.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(350);
        var lines = TestContext.Current.TestOutputHelper!.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Select(l => l[..l.IndexOf(':')]).ShouldBe(Enumerable.Range(1, 4).Select(n => $"kit copy tolerated share lock, attempt {n} of 5"));
    }

    [Fact]
    public void A_kit_copy_failing_for_another_reason_throws_without_a_second_attempt()
    {
        var (source, dest) = KitFile();
        var lines = new List<string>();

        Should.Throw<FileNotFoundException>(() => CopyKitFile(source + ".missing", dest, lines.Add));

        lines.ShouldBeEmpty();
    }

    private (string Root, string Held) HeldRoot()
    {
        var root = Path.Combine(_root, "doomed");
        Directory.CreateDirectory(root);
        var held = Path.Combine(root, "kit.ps1");
        File.WriteAllText(held, "kit");
        File.SetAttributes(held, FileAttributes.ReadOnly);
        return (root, held);
    }

    [Fact]
    public void A_briefly_held_test_root_is_deleted_after_the_tolerated_attempts()
    {
        var (root, held) = HeldRoot();
        using var holder = HoldOpen(held);
        var lines = new List<string>();

        // Released during the second wait, about 150 ms in.
        DeleteTestRoot(root, line => { lines.Add(line); if (lines.Count == 2) holder.Dispose(); });

        Directory.Exists(root).ShouldBeFalse();
        lines.Select(l => l[..l.IndexOf(':')]).ShouldBe(Enumerable.Range(1, 2).Select(n => $"test root delete tolerated share lock, attempt {n} of 5"));
    }

    [Fact]
    public void A_test_root_held_throughout_throws_on_the_fifth_attempt()
    {
        var (root, held) = HeldRoot();
        using var holder = HoldOpen(held);
        var elapsed = Stopwatch.StartNew();

        var error = Should.Throw<IOException>(() => DeleteTestRoot(root));

        error.HResult.ShouldBe(SharingViolation);
        // Four 100 ms waits, less timer granularity.
        elapsed.ElapsedMilliseconds.ShouldBeGreaterThanOrEqualTo(350);
        var lines = TestContext.Current.TestOutputHelper!.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Select(l => l[..l.IndexOf(':')]).ShouldBe(Enumerable.Range(1, 4).Select(n => $"test root delete tolerated share lock, attempt {n} of 5"));
    }

    [Fact]
    public void A_failure_other_than_a_share_lock_throws_without_a_second_attempt()
    {
        var failure = new IOException("disk full");
        var attempts = 0;
        var lines = new List<string>();

        var error = Should.Throw<IOException>(() => TolerateShareLock("test root delete", () => { attempts++; throw failure; }, lines.Add));

        error.ShouldBeSameAs(failure);
        attempts.ShouldBe(1);
        lines.ShouldBeEmpty();
    }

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

    // ---- cleanup rules and flag output (clean-merged-worktrees.ps1, remove-review-checkouts.ps1 -EmitFlags) ----

    private string AddTask(string name, string? from = null)
    {
        Run("git", Repo, "worktree", "add", "-q", "-b", "task/" + name, Checkout(name), from ?? "main").Exit.ShouldBe(0);
        return Checkout(name);
    }

    private static void Commit(string dir, string file, string content, string message = "work")
    {
        var full = Path.Combine(dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Run("git", dir, "add", "-A", "--", file).Exit.ShouldBe(0);
        Run("git", dir, "commit", "-q", "-m", message).Exit.ShouldBe(0);
    }

    private static string Git(string dir, params string[] args)
    {
        var r = Run("git", dir, args);
        r.Exit.ShouldBe(0, r.Err);
        return r.Out;
    }

    private (int Exit, string Out, string Err) Clean(string[] ids, params string[] flags)
    {
        var args = new[] { "-NoProfile", "-NonInteractive", "-File", Path.Combine(Repo, "scripts", "clean-merged-worktrees.ps1"), "-Id", string.Join(",", ids) };
        return Run("pwsh", Repo, args.Concat(flags).ToArray());
    }

    private bool BranchExists(string branch) => Run("git", Repo, "branch", "--list", branch).Out.Length > 0;

    private static List<JsonElement> Items(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return [];
        using var doc = JsonDocument.Parse(stdout);
        doc.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["items"]);
        return doc.RootElement.GetProperty("items").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static string Prop(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    // Story branch s2 and a task whose merge of it is not an ancestor of main; main holds both changes by other commits.
    private string MergedStoryTask(string name, bool extraInMerge)
    {
        Run("git", Repo, "checkout", "-q", "-b", "story").Exit.ShouldBe(0);
        Commit(Repo, "a.txt", "s2", "s2");
        Git(Repo, "checkout", "-q", "main");
        var wt = AddTask(name);
        Commit(wt, "b.txt", "t", "t");
        var t = Git(wt, "rev-parse", "HEAD");
        Git(wt, "merge", "--no-ff", "--no-commit", "-q", "story");
        if (extraInMerge) File.WriteAllText(Path.Combine(wt, "c.txt"), "extra");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-q", "-m", "Mt");
        Git(Repo, "merge", "--no-ff", "-q", "-m", "land story", "story");
        Git(Repo, "cherry-pick", t);
        return wt;
    }

    private void Ignored(string wt, string folder)
    {
        Directory.CreateDirectory(Path.Combine(wt, folder));
        File.WriteAllText(Path.Combine(wt, folder, "x.txt"), "x");
    }

    [Fact]
    public void Artifacts_and_agentworkflow_folders_do_not_keep_a_merged_copy()
    {
        Init();
        var wt = AddTask("S-1.a");
        Ignored(wt, "artifacts");
        Ignored(wt, ".agentworkflow");

        var r = Clean(["S-1"], "-Apply");

        r.Exit.ShouldBe(0, r.Out + r.Err);
        Directory.Exists(wt).ShouldBeFalse();
        BranchExists("task/S-1.a").ShouldBeFalse();
    }

    [Fact]
    public void A_task_that_merged_the_story_in_is_removed_and_its_branch_force_deleted()
    {
        Init();
        var wt = MergedStoryTask("S-1.a", extraInMerge: false);
        Run("git", Repo, "merge-base", "--is-ancestor", "task/S-1.a", "main").Exit.ShouldNotBe(0);
        Git(Repo, "cherry", "main", "task/S-1.a").ShouldNotContain("+");

        var r = Clean(["S-1"], "-Apply");

        r.Exit.ShouldBe(0, r.Out + r.Err);
        Directory.Exists(wt).ShouldBeFalse();
        BranchExists("task/S-1.a").ShouldBeFalse();
    }

    [Fact]
    public void A_merge_that_holds_content_main_lacks_keeps_the_copy_with_an_unmerged_flag()
    {
        Init();
        var wt = MergedStoryTask("S-1.a", extraInMerge: true);
        Git(Repo, "cherry", "main", "task/S-1.a").ShouldNotContain("+");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        Directory.Exists(wt).ShouldBeTrue();
        BranchExists("task/S-1.a").ShouldBeTrue();
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "signature").ShouldBe("cleanup-skipped|system|unmerged-commits");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void A_squashed_branch_is_removed_only_when_one_commit_on_main_matches_its_patch(int commits, bool removed)
    {
        Init();
        var wt = AddTask("S-1.a");
        for (var i = 1; i <= commits; i++) Commit(wt, $"u{i}.txt", $"{i}");
        Commit(Repo, "other.txt", "other");
        Git(Repo, "merge", "--squash", "-q", "task/S-1.a");
        Git(Repo, "commit", "-q", "-m", "squashed");

        var r = Clean(["S-1"], "-Apply");

        r.Exit.ShouldBe(removed ? 0 : 1, r.Out + r.Err);
        Directory.Exists(wt).ShouldBe(!removed);
        BranchExists("task/S-1.a").ShouldBe(!removed);
    }

    [Fact]
    public void A_branch_landed_on_main_and_then_reverted_there_is_kept_as_unmerged()
    {
        Init();
        var wt = AddTask("S-1.a");
        Commit(wt, "u.txt", "u");
        Commit(Repo, "other.txt", "other");
        Git(Repo, "cherry-pick", "task/S-1.a");
        Git(Repo, "revert", "--no-edit", "HEAD");
        Git(Repo, "cherry", "main", "task/S-1.a").ShouldStartWith("-");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        Directory.Exists(wt).ShouldBeTrue();
        BranchExists("task/S-1.a").ShouldBeTrue();
        Items(r.Out).Select(i => Prop(i, "signature")).ShouldBe(["cleanup-skipped|system|unmerged-commits"]);
    }

    [Fact]
    public void A_unique_commit_keeps_the_copy_and_files_one_flag_in_landing_mode()
    {
        Init();
        var wt = AddTask("S-1.a");
        Commit(wt, "u.txt", "u");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        Directory.Exists(wt).ShouldBeTrue();
        BranchExists("task/S-1.a").ShouldBeTrue();
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "type").ShouldBe("flag");
        Prop(items[0], "category").ShouldBe("cleanup-skipped");
        Prop(items[0], "title").ShouldContain("agents/worktrees/S-1.a");
        Prop(items[0], "title").ShouldContain("unmerged commits on task/S-1.a");
        Prop(items[0], "signature").ShouldBe("cleanup-skipped|system|unmerged-commits");
    }

    [Fact]
    public void Unsaved_tracked_changes_are_kept_byte_identical_and_flagged()
    {
        Init();
        var wt = AddTask("S-1.a");
        File.WriteAllText(Path.Combine(wt, "README.md"), "edited");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        File.ReadAllText(Path.Combine(wt, "README.md")).ShouldBe("edited");
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "title").ShouldEndWith("unsaved changes to tracked files");
        Prop(items[0], "description").ShouldContain("README.md");
        Prop(items[0], "signature").ShouldBe("cleanup-skipped|system|unsaved-changes");
    }

    [Fact]
    public void An_untracked_file_keeps_the_copy_and_is_named_in_the_flag()
    {
        Init();
        var wt = AddTask("S-1.a");
        File.WriteAllText(Path.Combine(wt, "notes.txt"), "n");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        File.Exists(Path.Combine(wt, "notes.txt")).ShouldBeTrue();
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "title").ShouldEndWith("untracked files: notes.txt");
        Prop(items[0], "signature").ShouldBe("cleanup-skipped|system|untracked-files");
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("artifacts2/x.txt")]
    [InlineData("x/artifacts/y.txt")]
    public void An_ignored_file_outside_the_removable_folders_keeps_the_copy(string file)
    {
        Init();
        var wt = AddTask("S-1.a");
        File.AppendAllText(Path.Combine(Repo, ".git", "info", "exclude"), "\n.env\nartifacts2/\nx/artifacts/\n");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(wt, file))!);
        File.WriteAllText(Path.Combine(wt, file), "x");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        Directory.Exists(wt).ShouldBeTrue();
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "title").ShouldContain("ignored files present: ");
        Prop(items[0], "signature").ShouldBe("cleanup-skipped|system|ignored-files");
    }

    [Fact]
    public void Obsolete_story_removes_the_story_copy_and_all_task_copies_with_their_branches_and_no_flag()
    {
        Init();
        Run("git", Repo, "worktree", "add", "-q", "-b", "agents/worktrees/S-1", Checkout("S-1")).Exit.ShouldBe(0);
        AddTask("S-1.a");
        AddTask("S-1.b");

        var r = Clean(["S-1"], "-KeepUnmergedBranch", "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBeEmpty();
        foreach (var n in new[] { "S-1", "S-1.a", "S-1.b" }) Directory.Exists(Checkout(n)).ShouldBeFalse(n);
        BranchExists("task/S-1.a").ShouldBeFalse();
        BranchExists("task/S-1.b").ShouldBeFalse();
        BranchExists("agents/worktrees/S-1").ShouldBeFalse();
    }

    [Fact]
    public void Obsolete_task_leaves_its_sibling_untouched()
    {
        Init();
        AddTask("S-1.a");
        var b = AddTask("S-1.b");
        var head = Git(b, "rev-parse", "HEAD");

        var r = Clean(["S-1.a"], "-KeepUnmergedBranch", "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        Directory.Exists(Checkout("S-1.a")).ShouldBeFalse();
        BranchExists("task/S-1.a").ShouldBeFalse();
        Directory.Exists(b).ShouldBeTrue();
        BranchExists("task/S-1.b").ShouldBeTrue();
        Git(b, "rev-parse", "HEAD").ShouldBe(head);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Obsolete_with_a_dirty_copy_keeps_it_and_flags_it(bool untracked)
    {
        Init();
        var wt = AddTask("S-1.a");
        File.WriteAllText(Path.Combine(wt, untracked ? "new.txt" : "README.md"), "dirty");

        var r = Clean(["S-1.a"], "-KeepUnmergedBranch", "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        File.ReadAllText(Path.Combine(wt, untracked ? "new.txt" : "README.md")).ShouldBe("dirty");
        BranchExists("task/S-1.a").ShouldBeTrue();
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "signature").ShouldBe(untracked ? "cleanup-skipped|system|untracked-files" : "cleanup-skipped|system|unsaved-changes");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_id_matches_itself_and_its_dotted_children_but_not_longer_ids(bool keepUnmerged)
    {
        Init();
        foreach (var n in new[] { "S-1", "S-1.a", "S-10", "S-10.a", "S-1x" }) AddTask(n);
        var flags = keepUnmerged ? new[] { "-KeepUnmergedBranch", "-Apply" } : new[] { "-Apply" };

        var r = Clean(["S-1"], flags);

        r.Exit.ShouldBe(0, r.Out + r.Err);
        foreach (var n in new[] { "S-1", "S-1.a" }) { Directory.Exists(Checkout(n)).ShouldBeFalse(n); BranchExists("task/" + n).ShouldBeFalse(n); }
        foreach (var n in new[] { "S-10", "S-10.a", "S-1x" }) { Directory.Exists(Checkout(n)).ShouldBeTrue(n); BranchExists("task/" + n).ShouldBeTrue(n); }
    }

    [Fact]
    public void A_trailing_dot_on_the_id_matches_like_the_bare_id()
    {
        Init();
        foreach (var n in new[] { "S-1", "S-1.a", "S-10" }) AddTask(n);

        var r = Clean(["S-1."], "-Apply");

        r.Exit.ShouldBe(0, r.Out + r.Err);
        Directory.Exists(Checkout("S-1")).ShouldBeFalse();
        Directory.Exists(Checkout("S-1.a")).ShouldBeFalse();
        Directory.Exists(Checkout("S-10")).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Assistant_isolation_copies_are_never_touched(bool obsolete)
    {
        Init();
        var claude = Path.Combine(Repo, ".claude", "worktrees");
        Git(Repo, "worktree", "add", "-q", "-b", "claude/S-1.a", Path.Combine(claude, "S-1.a"));
        Git(Repo, "worktree", "add", "-q", "-b", "claude/agent-abc", Path.Combine(claude, "agent-abc"));
        var heads = new[] { "S-1.a", "agent-abc" }.Select(n => Git(Path.Combine(claude, n), "rev-parse", "HEAD")).ToArray();

        var r = Clean(["S-1"], obsolete ? new[] { "-KeepUnmergedBranch", "-EmitFlags", "-Apply" } : new[] { "-EmitFlags", "-Apply" });

        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBeEmpty();
        foreach (var n in new[] { "S-1.a", "agent-abc" }) Directory.Exists(Path.Combine(claude, n)).ShouldBeTrue(n);
        BranchExists("claude/S-1.a").ShouldBeTrue();
        BranchExists("claude/agent-abc").ShouldBeTrue();
        Git(Path.Combine(claude, "S-1.a"), "rev-parse", "HEAD").ShouldBe(heads[0]);
    }

    [Fact]
    public void Obsolete_removes_a_clean_copy_with_unique_commits_but_keeps_its_branch_without_a_flag()
    {
        Init();
        var wt = AddTask("S-1.c");
        Commit(wt, "u1.txt", "1");
        Commit(wt, "u2.txt", "2");
        var shas = Git(Repo, "rev-list", "main..task/S-1.c").Split('\n');

        var r = Clean(["S-1.c"], "-KeepUnmergedBranch", "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBeEmpty();
        r.Err.ShouldContain("KEEP branch task/S-1.c");
        Directory.Exists(wt).ShouldBeFalse();
        Git(Repo, "rev-list", "main..task/S-1.c").Split('\n').ShouldBe(shas, ignoreOrder: true);
    }

    [Fact]
    public void Stdout_is_one_json_object_with_one_entry_per_kept_copy_and_logs_go_to_stderr()
    {
        Init();
        var dirty = AddTask("S-1.a");
        File.WriteAllText(Path.Combine(dirty, "README.md"), "edited");
        var untracked = AddTask("S-1.b");
        File.WriteAllText(Path.Combine(untracked, "n.txt"), "n");
        var unmerged = AddTask("S-1.c");
        Commit(unmerged, "u.txt", "u");
        var removable = AddTask("S-1.d");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        var items = Items(r.Out);
        items.Select(i => Prop(i, "signature")).ShouldBe(
            ["cleanup-skipped|system|unsaved-changes", "cleanup-skipped|system|untracked-files", "cleanup-skipped|system|unmerged-commits"], ignoreOrder: true);
        r.Err.ShouldContain("DO   remove worktree S-1.d");
        r.Err.ShouldContain("SKIP S-1.c");
        Directory.Exists(removable).ShouldBeFalse();
    }

    [Fact]
    public void No_kept_copies_means_empty_stdout()
    {
        Init();
        AddTask("S-1.a");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBeEmpty();
    }

    [Fact]
    public void A_main_tree_off_main_aborts_with_one_flag_and_exit_0()
    {
        Init();
        var wt = AddTask("S-1.a");
        Git(Repo, "checkout", "-q", "-b", "other");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        Directory.Exists(wt).ShouldBeTrue();
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "title").ShouldContain("cleanup did not run:");
    }

    [Fact]
    public void A_detached_copy_is_kept_with_a_detached_head_flag()
    {
        Init();
        AddCheckout("S-1.a");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        Directory.Exists(Checkout("S-1.a")).ShouldBeTrue();
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "title").ShouldEndWith("detached HEAD");
    }

    [Fact]
    public void A_locked_copy_is_flagged_and_the_others_are_still_cleaned()
    {
        Init();
        var locked = AddTask("S-1.a");
        var other = AddTask("S-1.b");
        Git(Repo, "worktree", "lock", locked);

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        r.Exit.ShouldBe(0, r.Err);
        Directory.Exists(other).ShouldBeFalse();
        Directory.Exists(locked).ShouldBeTrue();
        BranchExists("task/S-1.a").ShouldBeTrue();
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "title").ShouldEndWith("worktree remove failed");
    }

    [Fact]
    public void A_leftover_branch_with_a_merged_history_is_deleted_and_a_unique_one_follows_the_mode()
    {
        Init();
        MergedStoryTask("S-1.a", extraInMerge: false);
        Git(Repo, "branch", "task/S-1.d", "task/S-1.a");
        Git(Repo, "checkout", "-q", "-b", "task/S-1.e");
        Commit(Repo, "e.txt", "e");
        Git(Repo, "checkout", "-q", "main");

        var landing = Clean(["S-1.d", "S-1.e"], "-EmitFlags", "-Apply");

        BranchExists("task/S-1.d").ShouldBeFalse();
        BranchExists("task/S-1.e").ShouldBeTrue();
        var items = Items(landing.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "signature").ShouldBe("cleanup-skipped|system|unmerged-commits");

        var obsolete = Clean(["S-1.e"], "-KeepUnmergedBranch", "-EmitFlags", "-Apply");

        BranchExists("task/S-1.e").ShouldBeTrue();
        obsolete.Out.ShouldBeEmpty();
    }

    [Fact]
    public void A_second_run_is_a_no_op()
    {
        Init();
        AddTask("S-1.a");
        Clean(["S-1"], "-EmitFlags", "-Apply").Exit.ShouldBe(0);

        var again = Clean(["S-1"], "-EmitFlags", "-Apply");

        again.Exit.ShouldBe(0, again.Err);
        again.Out.ShouldBeEmpty();
    }

    [Fact]
    public void Odd_file_names_round_trip_through_the_flag_json()
    {
        Init();
        var wt = AddTask("S-1.a");
        var names = new[] { "with space.txt", "caf\u00e9 \u65e5\u672c.txt", new string('n', 150) + ".txt" };
        foreach (var n in names) File.WriteAllText(Path.Combine(wt, n), "x");

        var r = Clean(["S-1"], "-EmitFlags", "-Apply");

        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        foreach (var n in names) Prop(items[0], "description").ShouldContain(n);
        Prop(items[0], "title").ShouldNotContain("\n");
    }

    [Fact]
    public void A_dry_run_removes_nothing_and_emits_no_json()
    {
        Init();
        var clean = AddTask("S-1.a");
        var dirty = AddTask("S-1.b");
        File.WriteAllText(Path.Combine(dirty, "README.md"), "edited");

        var r = Clean(["S-1"], "-EmitFlags");

        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBeEmpty();
        Directory.Exists(clean).ShouldBeTrue();
        Directory.Exists(dirty).ShouldBeTrue();
        BranchExists("task/S-1.a").ShouldBeTrue();
    }

    [Fact]
    public void Review_checkout_cleanup_emits_one_flag_per_kept_checkout_and_exits_0()
    {
        Init();
        AddCheckout("rv-T-1");
        File.WriteAllText(Path.Combine(Checkout("rv-T-1"), "stray.txt"), "x");
        AddCheckout("rv-T-1.b");
        var script = Path.Combine(Repo, "scripts", "remove-review-checkouts.ps1");

        var r = Run("pwsh", Repo, "-NoProfile", "-NonInteractive", "-File", script, "-Repo", Repo, "-Id", "T-1", "-EmitFlags");

        r.Exit.ShouldBe(0, r.Err);
        r.Err.ShouldContain("kept agents/worktrees/rv-T-1 for T-1: uncommitted changes");
        var items = Items(r.Out);
        items.Count.ShouldBe(1);
        Prop(items[0], "title").ShouldBe("Cleanup kept agents/worktrees/rv-T-1: uncommitted changes");
        Prop(items[0], "category").ShouldBe("cleanup-skipped");
        Directory.Exists(Checkout("rv-T-1.b")).ShouldBeFalse();
        var none = Run("pwsh", Repo, "-NoProfile", "-NonInteractive", "-File", script, "-Repo", Repo, "-Id", "T-9", "-EmitFlags");
        none.Exit.ShouldBe(0);
        none.Out.ShouldBeEmpty();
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
