using System.Text;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

// scripts/prepare-task-worktree.ps1 against throwaway repos, with a stand-in for the suite. Case ids are the story's test plan (P1-P24).
public sealed class PrepareTaskWorktreeScriptTests : IDisposable
{
    private const string Story = StoryMergeRepo.Story;
    private const string FailOne = "Write-Output 'failed Ns.First (3ms)'; Write-Output 'total: 3'; exit 2";

    private readonly StoryMergeRepo _r = new();

    public void Dispose() => _r.Dispose();

    // A story branch with one commit of its own.
    private void StoryBranch()
    {
        _r.Branch(Story);
        _r.Commit(Story, ("story.cs", "story\n"));
    }

    private string Wt(string id) => _r.WorktreeOf(id);

    private string In(string id, params string[] args) => StoryMergeRepo.GitIn(Wt(id), args);

    private string Head(string id) => In(id, "rev-parse", "HEAD");

    private bool Holds(string id, string commit) => In(id, "rev-list", "HEAD").Split('\n').Contains(commit);

    private string? MergeHead(string id) =>
        In(id, "rev-parse", "--git-path", "MERGE_HEAD") is var path && File.Exists(Path.GetFullPath(path, Wt(id)))
            ? File.ReadAllText(Path.GetFullPath(path, Wt(id))).Trim()
            : null;

    private string[] Unmerged(string id) => In(id, "diff", "--name-only", "--diff-filter=U").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private string Read(string id, string file) => File.ReadAllText(Path.Combine(Wt(id), file));

    private void Prepared(string id, string deps = "")
    {
        var (exit, output, error) = _r.Prepare(id, deps);
        exit.ShouldBe(0, error);
        output.ShouldBeEmpty();
    }

    // The reason on stderr of a claim the script refuses.
    private string Refused(string id, string deps = "", params string[] extra)
    {
        var (exit, output, error) = _r.Prepare(id, deps, extra: extra);
        exit.ShouldBe(1, error);
        output.ShouldBeEmpty();
        return error;
    }

    private void NothingOpened(string id)
    {
        _r.Tip("task/" + id).ShouldBeNull();
        Directory.Exists(Wt(id)).ShouldBeFalse();
    }

    // A task branch with its worktree open, as after a first claim.
    private string Claimed(string id, params (string Path, string Content)[] files)
    {
        var tip = _r.Task(id, files);
        _r.Git("worktree", "add", "-q", Wt(id), "task/" + id);
        return tip;
    }

    // Records a refusal through the merge itself.
    private void MergeRefused(string id)
    {
        var (exit, output, error) = _r.Merge(id);
        exit.ShouldBe(0, error);
        output.ShouldBeEmpty();
        _r.Refusal(id).Out.ShouldNotBeEmpty();
        _r.Suite(StoryMergeRepo.Pass);
    }

    // Lands a task of another story on main with a merge commit.
    private string Landed(string id, params (string Path, string Content)[] files)
    {
        var tip = _r.Task(id, files);
        _r.Git("merge", "-q", "--no-ff", "-m", "land " + id, "task/" + id);
        return tip;
    }

    [Fact]
    public void P1_a_first_claim_starts_at_the_story_tip_with_its_dependencies()
    {
        var a = _r.Task("S-1.a", ("a.cs", "a\n"));
        var b = _r.Task("S-1.b", ("b.cs", "b\n"));
        _r.Merged("S-1.a");
        _r.Merged("S-1.b");
        var runs = _r.SuiteRuns.Count;

        Prepared("S-1.c", "task/S-1.a,task/S-1.b");

        In("S-1.c", "symbolic-ref", "HEAD").ShouldBe("refs/heads/task/S-1.c");
        Head("S-1.c").ShouldBe(_r.Tip(Story));
        Holds("S-1.c", a).ShouldBeTrue();
        Holds("S-1.c", b).ShouldBeTrue();
        _r.SuiteRuns.Count.ShouldBe(runs);
    }

    [Fact]
    public void P2_a_first_claim_without_story_branch_or_dependencies_starts_at_main()
    {
        var main = _r.Tip("main");
        _r.Git("checkout", "-q", "-b", "other");
        _r.Commit("other", ("other.cs", "other\n"));

        Prepared("S-1.c");

        Head("S-1.c").ShouldBe(main);
        _r.Tip(Story).ShouldBeNull();
    }

    [Fact]
    public void P3_older_done_dependencies_join_the_story_branch_after_one_suite_run()
    {
        StoryBranch();
        var a = _r.Task("S-1.a", ("a.cs", "a\n"));
        var b = _r.Task("S-1.b", ("b.cs", "b\n"));

        Prepared("S-1.c", "task/S-1.a,task/S-1.b");

        Head("S-1.c").ShouldBe(_r.Tip(Story));
        foreach (var tip in new[] { a, b })
        {
            _r.Contains(Story, tip).ShouldBeTrue();
            Holds("S-1.c", tip).ShouldBeTrue();
        }

        var run = _r.SuiteRuns.ShouldHaveSingleItem();
        run.ShouldContain("a.cs");
        run.ShouldContain("b.cs");
    }

    private void OlderDependencyThatFails(string row)
    {
        StoryBranch();
        if (row == "conflict") _r.Commit(Story, ("x.cs", "story\n"));
        _r.Task("S-1.a", ("x.cs", "task\n"));
        if (row == "failing") _r.Suite(FailOne);
        if (row == "no-results") _r.Suite("Write-Output 'Build FAILED.'; exit 1");
    }

    [Theory]
    [InlineData("conflict", "conflicts in", "x.cs")]
    [InlineData("failing", "Failed tests", "Ns.First")]
    [InlineData("no-results", "no test results", "Build FAILED.")]
    public void P4_older_dependencies_that_fail_refuse_the_claim(string row, string cause, string detail)
    {
        OlderDependencyThatFails(row);
        var story = _r.Tip(Story);

        var reason = Refused("S-1.c", "task/S-1.a");

        reason.ShouldContain("S-1.a");
        reason.ShouldContain(cause);
        reason.ShouldContain(detail);
        _r.Tip(Story).ShouldBe(story);
        NothingOpened("S-1.c");
    }

    [Fact]
    public void P5_one_conflicting_dependency_keeps_the_others_out_too()
    {
        _r.Branch(Story);
        var story = _r.Commit(Story, ("x.cs", "story\n"));
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Task("S-1.b", ("x.cs", "task\n"));

        var reason = Refused("S-1.c", "task/S-1.a,task/S-1.b");

        reason.ShouldContain("S-1.b");
        reason.ShouldContain("x.cs");
        _r.Tip(Story).ShouldBe(story);
        NothingOpened("S-1.c");
    }

    [Fact]
    public void P6_five_older_dependencies_create_the_story_branch()
    {
        var ids = Enumerable.Range(1, 5).Select(i => "S-1.d" + i).ToArray();
        var tips = ids.Select(id => _r.Task(id, (id + ".cs", id + "\n"))).ToArray();

        Prepared("S-1.c", string.Join(',', ids.Select(id => "task/" + id)));

        Head("S-1.c").ShouldBe(_r.Tip(Story));
        foreach (var tip in tips) Holds("S-1.c", tip).ShouldBeTrue();
        _r.SuiteRuns.Count.ShouldBe(1);
    }

    [Fact]
    public void P7_a_dependency_of_another_story_that_is_not_on_main_refuses_before_any_merge()
    {
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Task("S-2.x", ("s2.cs", "s2\n"));

        var reason = Refused("S-1.c", "task/S-1.a,task/S-2.x");

        reason.ShouldContain("S-2.x");
        reason.ShouldNotContain("S-1.a");
        NothingOpened("S-1.c");
        _r.Tip(Story).ShouldBeNull();
        _r.SuiteRuns.ShouldBeEmpty();
    }

    // Rows: no story branch, a story branch cut before S-2.x landed, the same with main and the story conflicting.
    private string OtherStoryOnMain(string row)
    {
        if (row != "no-story") StoryBranch();
        if (row == "conflict") _r.Commit(Story, ("x.cs", "story\n"));
        return Landed("S-2.x", row == "conflict" ? ("x.cs", "main\n") : ("s2.cs", "s2\n"));
    }

    [Theory]
    [InlineData("no-story")]
    [InlineData("older-story")]
    [InlineData("conflict")]
    public void P8_a_dependency_of_another_story_on_main_is_brought_in(string row)
    {
        var dep = OtherStoryOnMain(row);

        Prepared("S-1.c", "task/S-2.x");

        if (row == "conflict")
        {
            MergeHead("S-1.c").ShouldBe(_r.Tip("main"));
            Unmerged("S-1.c").ShouldBe(["x.cs"]);
            Read("S-1.c", "x.cs").ShouldContain("<<<<<<<");
        }
        else
        {
            Holds("S-1.c", dep).ShouldBeTrue();
            MergeHead("S-1.c").ShouldBeNull();
        }
    }

    [Theory]
    [InlineData("cherry-picked")]
    [InlineData("deleted")]
    public void P9_a_dependency_of_another_story_landed_another_way_is_accepted(string row)
    {
        if (row == "deleted")
        {
            Landed("S-2.x", ("s2.cs", "s2\n"));
            _r.Git("branch", "-q", "-D", "task/S-2.x");
        }
        else
        {
            var tip = _r.Task("S-2.x", ("s2.cs", "s2\n"));
            _r.Commit("main", ("first.cs", "first\n"));
            _r.Git("cherry-pick", tip);
        }

        Prepared("S-1.c", "task/S-2.x");

        File.Exists(Path.Combine(Wt("S-1.c"), "s2.cs")).ShouldBeTrue();
    }

    [Theory]
    [InlineData("S-1-T1", true)]
    [InlineData("S-10.a", false)]
    [InlineData("S-10-T1", false)]
    public void P10_only_the_story_s_own_ids_count_as_the_same_story(string dep, bool same)
    {
        var tip = _r.Task(dep, ("a.cs", "a\n"));

        if (same)
        {
            Prepared("S-1.c", "task/" + dep);
            _r.Contains(Story, tip).ShouldBeTrue();
            Holds("S-1.c", tip).ShouldBeTrue();
            return;
        }

        Refused("S-1.c", "task/" + dep).ShouldContain("another story");
        NothingOpened("S-1.c");
        _r.Tip(Story).ShouldBeNull();
    }

    [Fact]
    public void P11_a_reclaim_after_a_conflict_marks_the_conflicting_file()
    {
        _r.Branch(Story);
        var tip = Claimed("S-1.b", ("x.cs", "task\n"));
        var story = _r.Commit(Story, ("x.cs", "story\n"), ("story.cs", "story\n"));
        MergeRefused("S-1.b");

        Prepared("S-1.b");

        Head("S-1.b").ShouldBe(tip);
        MergeHead("S-1.b").ShouldBe(story);
        Unmerged("S-1.b").ShouldBe(["x.cs"]);
        Read("S-1.b", "x.cs").ShouldContain("<<<<<<<");
        Read("S-1.b", "story.cs").ShouldBe("story\n");
    }

    [Fact]
    public void P12_a_reclaim_after_failed_tests_holds_the_story_code()
    {
        StoryBranch();
        var tip = Claimed("S-1.b", ("b.cs", "b\n"));
        _r.Suite(FailOne);
        MergeRefused("S-1.b");

        Prepared("S-1.b");

        Holds("S-1.b", tip).ShouldBeTrue();
        Holds("S-1.b", _r.Tip(Story)!).ShouldBeTrue();
        MergeHead("S-1.b").ShouldBeNull();
        Unmerged("S-1.b").ShouldBeEmpty();
    }

    // The first task of a story, refused against main: rows conflict and failing test. Returns main.
    private string RefusedAgainstMain(string id, string row)
    {
        Claimed(id, ("x.cs", "task\n"));
        var main = _r.Commit("main", row == "conflict" ? ("x.cs", "main\n") : ("later.cs", "later\n"));
        if (row == "failing") _r.Suite(FailOne);
        MergeRefused(id);
        return main;
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("failing")]
    public void P13_a_reclaim_refused_against_main_merges_main_in(string row)
    {
        var main = RefusedAgainstMain("S-1.a", row);

        Prepared("S-1.a");

        if (row == "conflict")
        {
            MergeHead("S-1.a").ShouldBe(main);
            Unmerged("S-1.a").ShouldBe(["x.cs"]);
        }
        else
        {
            Holds("S-1.a", main).ShouldBeTrue();
            MergeHead("S-1.a").ShouldBeNull();
        }

        _r.Tip(Story).ShouldBeNull();
    }

    [Fact]
    public void P14_a_story_branch_created_since_the_refusal_is_merged_in()
    {
        Claimed("S-1.a", ("a.cs", "a\n"));
        _r.Suite(FailOne);
        MergeRefused("S-1.a");
        var b = _r.Task("S-1.b", ("b.cs", "b\n"));
        _r.Merged("S-1.b");

        Prepared("S-1.a");

        Holds("S-1.a", _r.Tip(Story)!).ShouldBeTrue();
        Holds("S-1.a", b).ShouldBeTrue();
    }

    // Everything an unchanged worktree keeps.
    private string[] State(string id, params string[] files) =>
    [
        Head(id),
        In(id, "ls-files", "-s"),
        In(id, "status", "--porcelain", "--untracked-files=all"),
        MergeHead(id) ?? "",
        .. files.Select(f => Convert.ToHexString(File.ReadAllBytes(Path.Combine(Wt(id), f)))),
    ];

    [Fact]
    public void P15_uncommitted_work_without_the_refused_against_code_refuses_naming_it()
    {
        StoryBranch();
        Claimed("S-1.b", ("b.cs", "b\n"));
        _r.Suite(FailOne);
        MergeRefused("S-1.b");
        StoryMergeRepo.Write(Wt("S-1.b"), "b.cs", "changed\n");
        StoryMergeRepo.Write(Wt("S-1.b"), "dir/new.cs", "new\n");
        var before = State("S-1.b", "b.cs", "dir/new.cs");

        var reason = Refused("S-1.b");

        reason.ShouldContain("uncommitted");
        reason.ShouldContain("b.cs");
        reason.ShouldContain("dir/new.cs");
        State("S-1.b", "b.cs", "dir/new.cs").ShouldBe(before);

        In("S-1.b", "add", "-A");
        In("S-1.b", "commit", "-q", "-m", "work");
        Prepared("S-1.b");
        Holds("S-1.b", _r.Tip(Story)!).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void P16_uncommitted_work_that_may_stay_is_left_alone(bool recorded)
    {
        StoryBranch();
        Claimed("S-1.b", ("b.cs", "b\n"));
        if (recorded)
        {
            _r.Suite(FailOne);
            MergeRefused("S-1.b");
            In("S-1.b", "merge", "-q", "--no-edit", _r.Tip(Story)!);
        }

        _r.Commit(Story, ("moved.cs", "moved\n"));
        StoryMergeRepo.Write(Wt("S-1.b"), "b.cs", "changed\n");
        StoryMergeRepo.Write(Wt("S-1.b"), "new.cs", "new\n");
        var before = State("S-1.b", "b.cs", "new.cs");

        Prepared("S-1.b");

        State("S-1.b", "b.cs", "new.cs").ShouldBe(before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void P17_a_merge_in_progress_is_left_alone(bool recorded)
    {
        _r.Branch(Story);
        Claimed("S-1.b", ("x.cs", "task\n"));
        _r.Commit(Story, ("x.cs", "story\n"));
        if (recorded) MergeRefused("S-1.b");
        Prepared("S-1.b");
        if (!recorded) Unmerged("S-1.b").ShouldBe(["x.cs"]);
        StoryMergeRepo.Write(Wt("S-1.b"), "x.cs", "half\n<<<<<<< left\n");
        _r.Commit(Story, ("moved.cs", "moved\n"));
        var before = State("S-1.b", "x.cs");

        Prepared("S-1.b");

        State("S-1.b", "x.cs").ShouldBe(before);
    }

    [Fact]
    public void P18_a_clean_reclaim_brings_the_new_commit_in_once()
    {
        StoryBranch();
        Claimed("S-1.b", ("b.cs", "b\n"));
        var added = _r.Commit(Story, ("moved.cs", "moved\n"));

        Prepared("S-1.b");
        Holds("S-1.b", added).ShouldBeTrue();
        var first = State("S-1.b");
        Prepared("S-1.b");

        State("S-1.b").ShouldBe(first);
    }

    // Everything a claim must not touch: where HEAD is, the worktree and every branch.
    private string[] WholeState(string id, params string[] files) =>
    [
        In(id, "rev-parse", "--abbrev-ref", "HEAD"),
        _r.Git("for-each-ref", "--format=%(refname) %(objectname)"),
        .. State(id, files),
    ];

    // Rows: the worktree is on another branch, detached with a commit of its own, on another branch with uncommitted work, or mid-merge there.
    [Theory]
    [InlineData("other-branch")]
    [InlineData("detached")]
    [InlineData("dirty")]
    [InlineData("merging")]
    public void A_worktree_off_its_task_branch_refuses_the_claim_and_changes_nothing(string row)
    {
        StoryBranch();
        Claimed("S-1.b", ("x.cs", "task\n"));
        var a = _r.Task("S-1.a", ("a.cs", "a\n"));
        if (row == "detached")
        {
            In("S-1.b", "checkout", "-q", "--detach");
            StoryMergeRepo.Write(Wt("S-1.b"), "extra.cs", "extra\n");
            In("S-1.b", "add", "-A");
            In("S-1.b", "commit", "-q", "-m", "extra");
        }
        else In("S-1.b", "checkout", "-q", "-b", "wip");

        if (row == "dirty") StoryMergeRepo.Write(Wt("S-1.b"), "x.cs", "changed\n");
        if (row == "merging")
        {
            _r.Commit(Story, ("x.cs", "story\n"));
            In("S-1.b", "merge", "-q", "--no-commit", "--no-ff", "-s", "ours", Story);
        }

        var at = row == "detached" ? "detached commit " + In("S-1.b", "rev-parse", "--short", "HEAD") : "branch wip";
        var before = WholeState("S-1.b", "x.cs");

        var reason = Refused("S-1.b", "task/S-1.a");

        reason.ShouldStartWith($"claim refused: agents/worktrees/S-1.b is at {at}, not on task/S-1.b");
        reason.ShouldContain("switch back to task/S-1.b");
        WholeState("S-1.b", "x.cs").ShouldBe(before);
        _r.SuiteRuns.ShouldBeEmpty();

        if (row == "dirty") In("S-1.b", "checkout", "-q", "--", "x.cs");
        if (row == "merging") In("S-1.b", "merge", "--abort");
        In("S-1.b", "switch", "-q", "task/S-1.b");
        // The conflicting story commit of the merging row would leave markers instead of a clean take-in.
        if (row != "merging")
        {
            Prepared("S-1.b", "task/S-1.a");
            Holds("S-1.b", _r.Tip(Story)!).ShouldBeTrue();
            Holds("S-1.b", a).ShouldBeTrue();
        }
        else
        {
            Prepared("S-1.b", "task/S-1.a");
            MergeHead("S-1.b").ShouldBe(_r.Tip(Story));
        }
    }

    [Fact]
    public void A_dependency_already_on_main_needs_no_story_branch_and_no_suite_run()
    {
        Landed("S-1.a", ("a.cs", "a\n"));

        Prepared("S-1.c", "task/S-1.a");

        Head("S-1.c").ShouldBe(_r.Tip("main"));
        _r.Tip(Story).ShouldBeNull();
        _r.SuiteRuns.ShouldBeEmpty();
    }

    [Fact]
    public void P19_a_long_reason_is_cut_to_under_1_KiB_with_a_count()
    {
        var names = Enumerable.Range(10, 40).Select(i => $"a_conflicting_file_with_a_long_name_\u00e9\u00e9\u00e9\u00e9_{i}.cs").ToArray();
        _r.Branch(Story);
        _r.Commit(Story, names.Select(n => (n, "story\n")).ToArray());
        _r.Task("S-1.a", names.Select(n => (n, "task\n")).ToArray());

        var reason = Refused("S-1.c", "task/S-1.a");

        Encoding.UTF8.GetByteCount(reason + Environment.NewLine).ShouldBeLessThan(1024);
        reason.ShouldContain("S-1.a");
        var shown = names.Count(reason.Contains);
        shown.ShouldBeGreaterThan(5);
        reason.ShouldEndWith($"and {40 - shown} more");
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("worktree")]
    public void P20_a_lock_or_git_failure_refuses_and_the_same_claim_works_later(string row)
    {
        StoryBranch();
        var story = _r.Tip(Story);
        var a = _r.Task("S-1.a", ("a.cs", "a\n"));
        // A file where the worktree root must be: `git worktree add` cannot create the folder.
        var blocked = Path.Combine(_r.Control, "blocked");
        var worktree = row == "worktree" ? Path.Combine(blocked, "S-1.c") : Wt("S-1.c");
        IDisposable? held = null;
        if (row == "worktree")
        {
            File.WriteAllText(blocked, "");
        }
        else
        {
            Directory.CreateDirectory(_r.LockFolder);
            held = new FileStream(Path.Combine(_r.LockFolder, "S-1.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        (int Exit, string Out, string Err) Claim() => _r.Prepare("S-1.c", "task/S-1.a", worktree: worktree, extra: ["-LockWaitSeconds", "2"]);
        var first = Claim();

        first.Exit.ShouldBe(1, first.Err);
        first.Err.ShouldContain(row == "worktree" ? "git worktree add" : "story merge lock for S-1 not obtained in 2s");
        _r.Tip(Story).ShouldBe(story);
        _r.Tip("task/S-1.c").ShouldBeNull();
        Directory.Exists(worktree).ShouldBeFalse();

        held?.Dispose();
        if (row == "worktree") File.Delete(blocked);
        var second = Claim();

        second.Exit.ShouldBe(0, second.Err);
        _r.Contains(Story, a).ShouldBeTrue();
        StoryMergeRepo.GitIn(worktree, "rev-list", "HEAD").Split('\n').ShouldContain(a);
    }

    public static TheoryData<string, string> BadNames()
    {
        var result = new TheoryData<string, string>();
        foreach (var parameter in new[] { "branch", "story", "base", "dep" })
            foreach (var name in new[] { "-x", "task/a..b", "task/a b", "task/a;b" })
                result.Add(parameter, name);
        return result;
    }

    [Theory]
    [MemberData(nameof(BadNames))]
    public void P21_a_bad_name_is_refused_before_any_write(string parameter, string name)
    {
        _r.Task("S-1.a", ("a.cs", "a\n"));
        var refs = _r.Git("for-each-ref");

        var (exit, output, _) = _r.Prepare("S-1.c",
            deps: parameter == "dep" ? "task/S-1.a," + name : "task/S-1.a",
            branch: parameter == "branch" ? name : null,
            story: parameter == "story" ? name : Story,
            @base: parameter == "base" ? name : "main");

        exit.ShouldBe(1);
        output.ShouldBeEmpty();
        _r.Git("for-each-ref").ShouldBe(refs);
        Directory.Exists(_r.WorktreeRoot).ShouldBeFalse();
        Directory.Exists(_r.LockFolder).ShouldBeFalse();
    }

    [Theory]
    [InlineData("older-merge")]
    [InlineData("older-conflict")]
    [InlineData("older-failing")]
    [InlineData("older-no-results")]
    [InlineData("other-no-story")]
    [InlineData("other-older-story")]
    [InlineData("other-conflict")]
    [InlineData("main-conflict")]
    [InlineData("main-failing")]
    public void P22_main_the_remote_and_the_main_checkout_are_unchanged(string row)
    {
        var id = "S-1.c";
        var deps = "task/S-1.a";
        if (row == "older-merge")
        {
            StoryBranch();
            _r.Task("S-1.a", ("a.cs", "a\n"));
        }
        else if (row.StartsWith("older-", StringComparison.Ordinal))
        {
            OlderDependencyThatFails(row[6..]);
        }
        else if (row.StartsWith("other-", StringComparison.Ordinal))
        {
            OtherStoryOnMain(row[6..]);
            deps = "task/S-2.x";
        }
        else
        {
            id = "S-1.a";
            deps = "";
            RefusedAgainstMain(id, row[5..]);
        }

        _r.Git("fetch", "-q", "origin");
        StoryMergeRepo.Write(_r.Repo, "y.cs", "uncommitted\n");
        string[] Snapshot() =>
        [
            _r.Git("for-each-ref", "refs/heads/main", "refs/remotes"),
            StoryMergeRepo.GitIn(_r.Origin, "for-each-ref"),
            _r.Git("symbolic-ref", "HEAD"),
            _r.Git("ls-files", "-s"),
            _r.Git("status", "--porcelain"),
            File.ReadAllText(Path.Combine(_r.Repo, "y.cs")),
        ];
        var before = Snapshot();

        var (exit, _, error) = _r.Prepare(id, deps);

        exit.ShouldBe(row is "older-conflict" or "older-failing" or "older-no-results" ? 1 : 0, error);
        Snapshot().ShouldBe(before);
    }

    [Fact]
    public void P23_a_worktree_deleted_by_hand_is_reopened_on_its_branch()
    {
        StoryBranch();
        var tip = Claimed("S-1.b", ("b.cs", "b\n"));
        var added = _r.Commit(Story, ("moved.cs", "moved\n"));
        Directory.Delete(Wt("S-1.b"), recursive: true);
        _r.Git("worktree", "prune");

        Prepared("S-1.b");

        In("S-1.b", "symbolic-ref", "HEAD").ShouldBe("refs/heads/task/S-1.b");
        Holds("S-1.b", tip).ShouldBeTrue();
        Holds("S-1.b", added).ShouldBeTrue();
    }

    [Fact]
    public void P24_after_a_hand_merge_the_worktree_is_cut_from_the_story_branch()
    {
        _r.Branch(Story);
        _r.Commit(Story, ("x.cs", "story\n"));
        var a = _r.Task("S-1.a", ("x.cs", "task\n"));
        var b = _r.Task("S-1.b", ("b.cs", "b\n"));
        Refused("S-1.c", "task/S-1.a,task/S-1.b");
        _r.Git("checkout", "-q", Story);
        _r.Git("merge", "-q", "--no-ff", "-X", "theirs", "-m", "a by hand", "task/S-1.a");
        _r.Git("merge", "-q", "--no-ff", "-m", "b by hand", "task/S-1.b");
        _r.Git("checkout", "-q", "main");
        var runs = _r.SuiteRuns.Count;

        Prepared("S-1.c", "task/S-1.a,task/S-1.b");

        Head("S-1.c").ShouldBe(_r.Tip(Story));
        Holds("S-1.c", a).ShouldBeTrue();
        Holds("S-1.c", b).ShouldBeTrue();
        _r.SuiteRuns.Count.ShouldBe(runs);
    }

    // Extra: with rerere on, git would otherwise stage a remembered resolution and the dev would see no conflict.
    [Fact]
    public void P25_a_conflict_that_rerere_would_resolve_is_still_marked()
    {
        _r.Branch(Story);
        Claimed("S-1.b", ("x.cs", "task\n"));
        _r.Commit(Story, ("x.cs", "story\n"));
        _r.RecordResolution("task/S-1.b", Story, "x.cs", "both\n");

        Prepared("S-1.b");

        Unmerged("S-1.b").ShouldBe(["x.cs"]);
        Read("S-1.b", "x.cs").ShouldContain("<<<<<<<");
    }
}
