using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// scripts/task-changed-files.ps1 against throwaway repos under Path.GetTempPath(); one fresh repo per test.
public sealed class TaskChangedFilesScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aw-tcf-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private static string ScriptPath()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "scripts", "task-changed-files.ps1");
            if (File.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("scripts/task-changed-files.ps1 not found above the test binary");
    }

    private static (int Exit, string Out, string Err) Run(string exe, string dir, params string[] args) => RunDated(exe, dir, null, args);

    private static (int Exit, string Out, string Err) RunDated(string exe, string dir, string? committerDate, string[] args)
    {
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        if (committerDate is not null) psi.Environment["GIT_COMMITTER_DATE"] = committerDate;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var outputTask = p.StandardOutput.ReadToEndAsync();
        var errorTask = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, outputTask.Result, errorTask.Result.Trim());
    }

    private static void Git(string repo, params string[] args)
    {
        var result = Run("git", repo, ["-c", "user.name=aw-test", "-c", "user.email=aw-test@example.invalid", "-c", "commit.gpgsign=false", .. args]);
        result.Exit.ShouldBe(0, result.Err + result.Out);
    }

    private static void Write(string repo, string path, string content)
    {
        var full = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void Commit(string repo, string path, string content = "x")
    {
        Write(repo, path, content);
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "add " + path);
    }

    private static void Branch(string repo, string name, string from) => Git(repo, "checkout", "-q", "-b", name, from);

    private static void Merge(string repo, string other) => Git(repo, "merge", "-q", "--no-ff", "-m", "merge " + other, other);

    private string NewRepo()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "config", "core.autocrlf", "false");
        Commit(repo, "README");
        return repo;
    }

    // main, A, B, X, C (from A, merges B, own c and a edit, merges X), later main2 and a2, D = C + d, E = X + e.
    private string Fixture()
    {
        var repo = NewRepo();
        Branch(repo, "task/A", "main"); Commit(repo, "a/a.txt", "a");
        Branch(repo, "task/B", "main"); Commit(repo, "b/b.txt");
        Branch(repo, "task/X", "main"); Commit(repo, "x/x.txt");
        Branch(repo, "task/C", "task/A");
        Merge(repo, "task/B");
        Commit(repo, "c/c.txt");
        Commit(repo, "a/a.txt", "a edited");
        Merge(repo, "task/X");
        Git(repo, "checkout", "-q", "main"); Commit(repo, "main2.txt");
        Git(repo, "checkout", "-q", "task/A"); Commit(repo, "a/a2.txt");
        Branch(repo, "task/D", "task/C"); Commit(repo, "d/d.txt");
        Branch(repo, "task/E", "task/X"); Commit(repo, "e/e.txt");
        return repo;
    }

    private (int Exit, string Out, string Err) Script(string worktree, string[] extra) =>
        Run("pwsh", _root, ["-NoProfile", "-NonInteractive", "-File", ScriptPath(), "-Worktree", worktree, "-Base", "main", .. extra]);

    private (int Exit, string Out, string Err) On(string repo, string branch, string? deps)
    {
        Git(repo, "checkout", "-q", branch);
        return Script(repo, deps is null ? [] : ["-Deps", deps]);
    }

    private static string Lines(params string[] paths) => string.Concat(paths.Select(p => p + "\n"));

    private string Expect(string repo, string branch, string? deps, string expected)
    {
        var r = On(repo, branch, deps);
        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBe(expected);
        return r.Out;
    }

    [Fact]
    public void S1_empty_deps_gives_the_plain_main_diff()
    {
        var repo = NewRepo();
        Branch(repo, "task/T", "main"); Commit(repo, "src/A.cs"); Commit(repo, "src/B.cs");

        var r = On(repo, "task/T", "");

        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBe(Lines("src/A.cs", "src/B.cs"));
    }

    [Fact]
    public void S2_deps_omitted_equals_plain_git_diff()
    {
        var repo = NewRepo();
        Branch(repo, "task/T", "main"); Commit(repo, "src/A.cs"); Commit(repo, "src/B.cs");

        var r = On(repo, "task/T", null);

        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBe(Lines("src/A.cs", "src/B.cs"));
        r.Out.ShouldBe(Run("git", repo, "diff", "--name-only", "main...HEAD").Out.Replace("\r\n", "\n"));
    }

    [Fact]
    public void S3_a_merged_dependency_files_are_not_own()
    {
        var repo = NewRepo();
        Branch(repo, "task/A", "main"); Commit(repo, "a/a.txt"); Commit(repo, "a/other.txt");
        Branch(repo, "task/T", "main"); Merge(repo, "task/A"); Commit(repo, "c/c.txt");

        Expect(repo, "task/T", "task/A", Lines("c/c.txt"));
    }

    [Fact]
    public void S4_a_dependency_file_edited_again_is_own()
    {
        var repo = NewRepo();
        Branch(repo, "task/A", "main"); Commit(repo, "a/a.txt", "a"); Commit(repo, "a/other.txt");
        Branch(repo, "task/T", "main"); Merge(repo, "task/A"); Commit(repo, "c/c.txt"); Commit(repo, "a/a.txt", "edited");

        Expect(repo, "task/T", "task/A", Lines("a/a.txt", "c/c.txt"));
    }

    [Fact]
    public void S5_branched_from_the_dependency_tip_without_merge()
    {
        var repo = NewRepo();
        Branch(repo, "task/A", "main"); Commit(repo, "a/a.txt");
        Branch(repo, "task/T", "task/A"); Commit(repo, "c/c.txt");

        Expect(repo, "task/T", "task/A", Lines("c/c.txt"));
    }

    [Fact]
    public void S6_chain_subtracts_the_whole_dependency_branch()
    {
        var repo = Fixture();

        Expect(repo, "task/D", "task/C", Lines("d/d.txt"));
    }

    [Fact]
    public void S7_merged_non_dependency_stays_own_and_run_is_idempotent()
    {
        var repo = Fixture();

        var first = Expect(repo, "task/C", "task/A,task/B", Lines("a/a.txt", "c/c.txt", "x/x.txt"));
        var second = On(repo, "task/C", "task/A,task/B");

        second.Out.ShouldBe(first);
    }

    [Fact]
    public void S8_branch_cut_from_a_non_dependency_tip_is_refused_like_a_merge()
    {
        var repo = Fixture();

        Expect(repo, "task/E", "task/A", Lines("e/e.txt", "x/x.txt"));
    }

    [Fact]
    public void S9_fixture_without_deps_lists_every_main_diff_path()
    {
        var repo = Fixture();

        Expect(repo, "task/C", "", Lines("a/a.txt", "b/b.txt", "c/c.txt", "x/x.txt"));
    }

    [Fact]
    public void S10_two_deps_subtract_both_in_any_order()
    {
        var repo = Fixture();

        Expect(repo, "task/C", "task/A,task/B", Lines("a/a.txt", "c/c.txt", "x/x.txt"));
        Expect(repo, "task/C", "task/B,task/A", Lines("a/a.txt", "c/c.txt", "x/x.txt"));
    }

    [Fact]
    public void S11_dependency_commits_made_after_merging_are_ignored()
    {
        var repo = Fixture();

        var none = On(repo, "task/C", "");
        var withA = On(repo, "task/C", "task/A");

        none.Out.ShouldNotContain("a2.txt");
        withA.Out.ShouldNotContain("a2.txt");
        withA.Out.ShouldContain("a/a.txt\n");
    }

    [Fact]
    public void S12_missing_dependency_branch_counts_files_as_own()
    {
        var repo = Fixture();

        Expect(repo, "task/C", "task/gone", Lines("a/a.txt", "b/b.txt", "c/c.txt", "x/x.txt"));
    }

    [Fact]
    public void S13_missing_dependency_is_skipped_and_present_one_is_subtracted()
    {
        var repo = Fixture();

        Expect(repo, "task/C", "task/gone,task/B", Lines("a/a.txt", "c/c.txt", "x/x.txt"));
    }

    [Fact]
    public void S14_empty_entries_are_skipped()
    {
        var repo = Fixture();

        Expect(repo, "task/C", "task/A,,task/B,", Lines("a/a.txt", "c/c.txt", "x/x.txt"));
    }

    [Theory]
    [InlineData("-rf")]
    [InlineData("--output=out.txt")]
    [InlineData("a b")]
    [InlineData("a;b")]
    [InlineData("$(whoami)")]
    [InlineData("`x")]
    [InlineData("../x")]
    [InlineData("task/A,-p")]
    public void S15_bad_dependency_names_are_refused_before_any_git_diff(string deps)
    {
        var repo = Fixture();
        Git(repo, "checkout", "-q", "task/C");

        var r = Script(repo, ["-Deps:" + deps]);

        r.Exit.ShouldBe(1);
        r.Out.ShouldBeEmpty();
        r.Err.ShouldContain("refused dep");
        Run("git", repo, "status", "--porcelain").Out.ShouldBeEmpty();
        File.Exists(Path.Combine(repo, "out.txt")).ShouldBeFalse();
    }

    [Fact]
    public void S16_dotted_names_work_and_git_is_never_called_through_a_string()
    {
        var repo = NewRepo();
        Branch(repo, "task/AGENTWF-US-434.c", "main"); Commit(repo, "c/c.txt");
        Branch(repo, "task/T", "main"); Merge(repo, "task/AGENTWF-US-434.c"); Commit(repo, "t/t.txt");

        Expect(repo, "task/T", "task/AGENTWF-US-434.c", Lines("t/t.txt"));

        var source = File.ReadAllText(ScriptPath());
        source.ShouldNotContain("Invoke-Expression");
        source.ShouldNotContain("iex ");
        source.ShouldContain("& git @gitArgs");
        source.ShouldContain("'--')");
    }

    [Theory]
    [InlineData("nope", false)]
    [InlineData("main", true)]
    public void S17_git_errors_refuse(string baseBranch, bool notARepo)
    {
        var repo = Fixture();
        Git(repo, "checkout", "-q", "task/C");
        var dir = notARepo ? Path.Combine(_root, "notarepo") : repo;
        Directory.CreateDirectory(dir);

        var r = Run("pwsh", _root, "-NoProfile", "-NonInteractive", "-File", ScriptPath(), "-Worktree", dir, "-Base", baseBranch, "-Deps", "task/A");

        r.Exit.ShouldNotBe(0);
        r.Err.ShouldContain("git diff");
        r.Out.ShouldBeEmpty();
    }

    [Fact]
    public void S18_rename_and_delete_list_both_paths()
    {
        var repo = NewRepo();
        Commit(repo, "orig/a.txt", "a content line one\nline two\nline three\n");
        Commit(repo, "orig/b.txt");
        Branch(repo, "task/A", "main"); Commit(repo, "other.txt");
        Branch(repo, "task/T", "main");
        Git(repo, "mv", "orig/a.txt", "orig/moved.txt");
        Git(repo, "rm", "-q", "orig/b.txt");
        Git(repo, "commit", "-q", "-m", "rename and delete");

        Expect(repo, "task/T", "task/A", Lines("orig/a.txt", "orig/b.txt", "orig/moved.txt"));
    }

    [Fact]
    public void S19_conflict_resolved_differently_from_both_deps_is_own()
    {
        var repo = NewRepo();
        Commit(repo, "shared.txt", "base");
        Branch(repo, "task/A", "main"); Commit(repo, "shared.txt", "from a");
        Branch(repo, "task/B", "main"); Commit(repo, "shared.txt", "from b");
        Branch(repo, "task/T", "task/A");
        Run("git", repo, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "merge", "--no-ff", "-m", "merge B", "task/B").Exit.ShouldBe(1);
        Write(repo, "shared.txt", "resolved");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "resolve");

        Expect(repo, "task/T", "task/A,task/B", Lines("shared.txt"));
    }

    [Fact]
    public void S20_merge_that_restores_main_content_is_not_seen()
    {
        var repo = NewRepo();
        Commit(repo, "f.txt", "base");
        Branch(repo, "task/A", "main"); Commit(repo, "f.txt", "from a");
        Branch(repo, "task/T", "main"); Merge(repo, "task/A");
        Write(repo, "f.txt", "base");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", "restore");

        Expect(repo, "task/T", "task/A", "");
    }

    [Fact]
    public void S21_output_is_raw_sorted_unique_and_empty_when_nothing_is_own()
    {
        var repo = NewRepo();
        Branch(repo, "task/A", "main"); Commit(repo, "a.txt");
        Branch(repo, "task/T", "main"); Merge(repo, "task/A");
        Commit(repo, "docs/\u00e9 x.md"); Commit(repo, "docs/b.md"); Commit(repo, "docs/A.md");
        Git(repo, "checkout", "-q", "main"); Commit(repo, "main2.txt");

        Expect(repo, "task/T", "task/A", Lines("docs/A.md", "docs/b.md", "docs/\u00e9 x.md"));

        Branch(repo, "task/M", "main"); Merge(repo, "task/A");
        Expect(repo, "task/M", "task/A", "");
    }

    [Fact]
    public void S22_a_dependency_branch_never_merged_or_branched_from_changes_nothing()
    {
        var repo = Fixture();
        Branch(repo, "task/Z", "main"); Commit(repo, "z/z.txt");

        var withDep = On(repo, "task/C", "task/Z");
        var without = On(repo, "task/C", "");

        withDep.Exit.ShouldBe(0, withDep.Err);
        withDep.Out.ShouldBe(without.Out);
    }

    private const string StoryBranch = "agents/worktrees/S-1";

    // Merges a new sibling branch, cut from main, into the story branch (created from main on first use).
    private static void JoinStory(string repo, string sibling, Action change)
    {
        if (Run("git", repo, "rev-parse", "--verify", "--quiet", "refs/heads/" + StoryBranch).Exit != 0) Git(repo, "branch", StoryBranch, "main");
        Branch(repo, sibling, "main");
        change();
        Git(repo, "checkout", "-q", StoryBranch);
        Merge(repo, sibling);
    }

    private static void CommitAll(string repo, string message)
    {
        Git(repo, "add", "-A");
        Git(repo, "commit", "-q", "-m", message);
    }

    private static void MergeConflicting(string repo, string other) =>
        Run("git", repo, "-c", "user.name=aw-test", "-c", "user.email=aw-test@example.invalid", "merge", "--no-ff", "-m", "merge " + other, other).Exit.ShouldBe(1);

    private void ExpectOwn(string repo, string? deps, params string[] paths)
    {
        Git(repo, "checkout", "-q", "task/T");
        var r = Script(repo, ["-Story", StoryBranch, .. deps is null ? Array.Empty<string>() : ["-Deps", deps]]);
        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBe(Lines(paths));
    }

    [Fact]
    public void G1_an_inherited_sibling_file_is_not_own()
    {
        var repo = NewRepo();
        JoinStory(repo, "task/S", () => Commit(repo, "S"));
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A");

        ExpectOwn(repo, null, "A");
    }

    [Fact]
    public void G2_a_file_changed_by_a_sibling_and_main_and_merged_automatically_is_not_own()
    {
        var repo = NewRepo();
        Commit(repo, "F", "1\n2\n3\n4\n5\n6\n7\n8\n9\n");
        JoinStory(repo, "task/S", () => Commit(repo, "F", "sibling\n2\n3\n4\n5\n6\n7\n8\n9\n"));
        Git(repo, "checkout", "-q", "main"); Commit(repo, "F", "1\n2\n3\n4\n5\n6\n7\n8\nmain\n");
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A");
        Merge(repo, "main");

        ExpectOwn(repo, null, "A");
    }

    [Fact]
    public void G3_inherited_files_the_task_edits_deletes_or_renames_are_own()
    {
        var repo = NewRepo();
        Commit(repo, "S", "s\n"); Commit(repo, "T", "t\n"); Commit(repo, "U", "u\n");
        JoinStory(repo, "task/sib", () => { Commit(repo, "S", "s2\n"); Commit(repo, "T", "t2\n"); Commit(repo, "U", "u2\n"); });
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A");
        Write(repo, "S", "s3\n");
        Git(repo, "rm", "-q", "T");
        Git(repo, "mv", "U", "V");
        CommitAll(repo, "edit delete rename");

        ExpectOwn(repo, null, "A", "S", "T", "U", "V");
    }

    [Fact]
    public void G4_a_resolved_conflict_with_the_story_is_own()
    {
        var repo = NewRepo();
        Commit(repo, "x.cs", "base");
        JoinStory(repo, "task/S", () => { Commit(repo, "x.cs", "sibling"); Commit(repo, "s.txt"); });
        Branch(repo, "task/T", "main"); Commit(repo, "A"); Commit(repo, "x.cs", "task");
        MergeConflicting(repo, StoryBranch);
        Write(repo, "x.cs", "resolved");
        CommitAll(repo, "resolve");

        ExpectOwn(repo, null, "A", "x.cs");
    }

    [Fact]
    public void G5_a_resolved_conflict_between_main_and_story_is_own()
    {
        var repo = NewRepo();
        Commit(repo, "x.cs", "base");
        JoinStory(repo, "task/S", () => { Commit(repo, "x.cs", "sibling"); Commit(repo, "s.txt"); });
        Git(repo, "checkout", "-q", "main"); Commit(repo, "x.cs", "main"); Commit(repo, "m.txt");
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A");
        MergeConflicting(repo, "main");
        Write(repo, "x.cs", "resolved");
        CommitAll(repo, "resolve");
        Run("git", repo, "merge-tree", "--write-tree", "main", StoryBranch).Exit.ShouldBe(1);

        ExpectOwn(repo, null, "A", "x.cs");
    }

    [Theory]
    [InlineData(null, null, new[] { "a/a.txt", "b/b.txt", "c/c.txt", "x/x.txt" })]
    [InlineData(null, "task/A,task/B", new[] { "a/a.txt", "c/c.txt", "x/x.txt" })]
    [InlineData("agents/worktrees/none", null, new[] { "a/a.txt", "b/b.txt", "c/c.txt", "x/x.txt" })]
    [InlineData("agents/worktrees/none", "task/A,task/B", new[] { "a/a.txt", "c/c.txt", "x/x.txt" })]
    public void G6_without_a_story_branch_the_output_is_unchanged(string? story, string? deps, string[] expected)
    {
        var repo = Fixture();
        Git(repo, "checkout", "-q", "task/C");

        var r = Script(repo, [.. story is null ? Array.Empty<string>() : ["-Story", story], .. deps is null ? Array.Empty<string>() : ["-Deps", deps]]);

        r.Exit.ShouldBe(0, r.Err);
        r.Out.ShouldBe(Lines(expected));
    }

    [Fact]
    public void G7_story_commits_made_after_the_task_took_it_in_are_ignored()
    {
        var repo = NewRepo();
        JoinStory(repo, "task/S", () => Commit(repo, "S"));
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A", "task");
        JoinStory(repo, "task/later", () => { Commit(repo, "N"); Commit(repo, "A", "later"); });

        ExpectOwn(repo, null, "A");
    }

    [Fact]
    public void G8_the_story_branch_wins_over_a_tag_of_the_same_name()
    {
        var repo = NewRepo();
        JoinStory(repo, "task/S", () => Commit(repo, "S"));
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A");
        Git(repo, "tag", StoryBranch, "task/T");

        ExpectOwn(repo, null, "A");
    }

    [Theory]
    [InlineData("-x", false, "refused -Story")]
    [InlineData("a..b", false, "refused -Story")]
    [InlineData("a b", false, "refused -Story")]
    [InlineData(StoryBranch, true, "git rev-parse")]
    public void G9_bad_story_names_and_git_errors_refuse(string story, bool notARepo, string reason)
    {
        var repo = Fixture();
        var dir = notARepo ? Path.Combine(_root, "notarepo") : repo;
        Directory.CreateDirectory(dir);

        var r = Script(dir, ["-Story:" + story]);

        r.Exit.ShouldNotBe(0);
        r.Err.ShouldContain(reason);
        r.Out.ShouldBeEmpty();
    }

    // The sibling adds N, which main never has; the task inherits it through the story branch.
    private string SiblingOnlyFile()
    {
        var repo = NewRepo();
        JoinStory(repo, "task/S", () => Commit(repo, "N", "sibling file\n"));
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A");
        return repo;
    }

    // R is on main and a sibling changes it; the task inherits the change through the story branch.
    private string InheritedChange()
    {
        var repo = NewRepo();
        Commit(repo, "R", "main content");
        JoinStory(repo, "task/S", () => Commit(repo, "R", "sibling content"));
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A");
        return repo;
    }

    private static void DeleteN(string repo)
    {
        Git(repo, "rm", "-q", "N");
        CommitAll(repo, "delete N");
    }

    private static void SetRBack(string repo) => Commit(repo, "R", "main content");

    [Fact]
    public void G10_deleting_a_sibling_only_file_is_own()
    {
        var repo = SiblingOnlyFile();
        DeleteN(repo);

        ExpectOwn(repo, null, "A", "N");
    }

    [Fact]
    public void G11_renaming_a_sibling_only_file_lists_both_paths()
    {
        var repo = SiblingOnlyFile();
        Git(repo, "mv", "N", "N2");
        CommitAll(repo, "rename N");

        ExpectOwn(repo, null, "A", "N", "N2");
    }

    [Fact]
    public void G12_an_inherited_change_set_back_to_main_is_own()
    {
        var repo = InheritedChange();
        SetRBack(repo);

        ExpectOwn(repo, null, "A", "R");
    }

    [Theory]
    [InlineData(false, "N")]
    [InlineData(true, "R")]
    public void G13_deps_do_not_hide_own_changes(bool setBack, string path)
    {
        var repo = setBack ? InheritedChange() : SiblingOnlyFile();
        JoinStory(repo, "task/dep", () => Commit(repo, "dep.txt"));
        Git(repo, "checkout", "-q", "task/T");
        Merge(repo, StoryBranch);
        if (setBack) SetRBack(repo); else DeleteN(repo);

        ExpectOwn(repo, "task/dep", "A", path);
    }

    [Fact]
    public void G14_files_of_a_dependency_missing_from_the_story_branch_are_own()
    {
        var repo = NewRepo();
        JoinStory(repo, "task/S", () => Commit(repo, "S"));
        Branch(repo, "task/dep", "main"); Commit(repo, "D");
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A");
        Merge(repo, "task/dep");

        ExpectOwn(repo, "task/dep", "A", "D");
    }

    [Fact]
    public void G15_a_sibling_file_is_not_own_when_head_and_story_have_two_merge_bases()
    {
        var repo = NewRepo();
        JoinStory(repo, "task/S", () => Commit(repo, "S"));
        Branch(repo, "task/T", StoryBranch); Commit(repo, "A");
        Git(repo, "checkout", "-q", "main"); Write(repo, "M", "m");
        Git(repo, "add", "-A");
        // Dated after S, so that a single merge base is M and drops S.
        RunDated("git", repo, "2090-01-01T00:00:00Z", ["-c", "user.name=aw-test", "-c", "user.email=aw-test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "M"]).Exit.ShouldBe(0);
        Git(repo, "checkout", "-q", "task/T"); Merge(repo, "main");
        JoinStory(repo, "task/U", () => Commit(repo, "U"));
        Run("git", repo, "merge-base", "--all", StoryBranch, "task/T").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(2);
        // The script must not depend on the identity of its caller.
        Git(repo, "config", "user.name", "");

        ExpectOwn(repo, null, "A");
    }

    // The same criss-cross between main and HEAD: each merged P and Q itself.
    [Fact]
    public void G16_files_are_not_own_when_head_and_main_have_two_merge_bases()
    {
        var repo = NewRepo();
        Git(repo, "branch", StoryBranch, "main");
        Branch(repo, "task/P", "main"); Commit(repo, "p.txt");
        Branch(repo, "task/Q", "main"); Commit(repo, "q.txt");
        Branch(repo, "task/T", "task/P"); Merge(repo, "task/Q"); Commit(repo, "A");
        Git(repo, "checkout", "-q", "main"); Merge(repo, "task/Q"); Merge(repo, "task/P");

        ExpectOwn(repo, null, "A");
    }
}
