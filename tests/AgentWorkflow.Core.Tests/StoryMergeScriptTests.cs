using System.Text.Json;
using Shouldly;

namespace AgentWorkflow.Core.Tests;

// scripts/merge-task.ps1 and merge-refusal.ps1 against throwaway repos, with a stand-in for the suite. Case ids are the story's test plan (M1-M24).
public sealed class StoryMergeScriptTests : IDisposable
{
    private const string Story = StoryMergeRepo.Story;
    private const string FailTwo = "Write-Output 'failed Ns.First (3ms)'; Write-Output 'failed Ns.Second (1s 20ms)'; Write-Output 'total: 3'; exit 2";

    private readonly StoryMergeRepo _r = new();

    public void Dispose() => _r.Dispose();

    // A story branch with one commit of its own.
    private void StoryBranch()
    {
        _r.Branch(Story);
        _r.Commit(Story, ("story.cs", "story\n"));
    }

    // The single finding merge-refusal.ps1 prints for the task.
    private (string Title, string Text) Finding(string id = "S-1.a")
    {
        var (exit, output, error) = _r.Refusal(id);
        exit.ShouldBe(0, error);
        using var json = JsonDocument.Parse(output);
        json.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["outcome", "findings"]);
        json.RootElement.GetProperty("outcome").GetString().ShouldBe("findings");
        var finding = json.RootElement.GetProperty("findings").EnumerateArray().ToList().ShouldHaveSingleItem();
        finding.EnumerateObject().Select(p => p.Name).ShouldBe(["title", "text"]);
        return (finding.GetProperty("title").GetString()!, finding.GetProperty("text").GetString()!);
    }

    private void Refused(string id = "S-1.a", params string[] extra)
    {
        var (exit, output, error) = _r.Merge(id, extra);
        exit.ShouldBe(0, error);
        output.ShouldBeEmpty();
    }

    private void NoFinding(string id = "S-1.a")
    {
        var (exit, output, error) = _r.Refusal(id);
        exit.ShouldBe(0, error);
        output.ShouldBeEmpty();
    }

    private static string Failed(string branch, params string[] names) =>
        $"The test suite fails once {branch} is merged into the story branch. Failed tests:\n{string.Join('\n', names)}";

    private static string Conflicts(string branch, params string[] files) =>
        $"Merging {branch} into the story branch conflicts in:\n{string.Join('\n', files)}";

    private static string NoResults(params string[] why) => $"The test run on the merge of task/S-1.a gave no test results:\n{string.Join('\n', why)}";

    [Fact]
    public void M1_a_clean_merge_moves_the_story_branch_after_one_suite_run_on_the_merged_tree()
    {
        StoryBranch();
        var tip = _r.Task("S-1.a", ("a.cs", "a\n"));

        var commit = _r.Merged("S-1.a");

        _r.Tip(Story).ShouldBe(commit);
        _r.Git("rev-list", "--parents", "-n1", commit).Split(' ').Length.ShouldBe(3);
        _r.Contains(Story, tip).ShouldBeTrue();
        _r.SuiteRuns.ShouldHaveSingleItem().ShouldBe(["a.cs", "story.cs", "x.cs", "y.cs", "z.cs"]);
        Directory.Exists(_r.Throwaway()).ShouldBeFalse();
    }

    [Fact]
    public void M2_a_missing_story_branch_starts_at_main()
    {
        var tip = _r.Task("S-1.a", ("a.cs", "a\n"));
        var main = _r.Commit("main", ("later.cs", "later\n"));

        var commit = _r.Merged("S-1.a");

        _r.Tip(Story).ShouldBe(commit);
        _r.Contains(Story, main).ShouldBeTrue();
        _r.Contains(Story, tip).ShouldBeTrue();
    }

    [Fact]
    public void M3_a_conflict_refuses_naming_only_the_conflicted_files()
    {
        _r.Branch(Story);
        var story = _r.Commit(Story, ("x.cs", "story\n"), ("y.cs", "story\n"));
        _r.Task("S-1.a", ("x.cs", "task\n"), ("y.cs", "task\n"), ("z.cs", "task\n"));

        Refused();

        Finding().ShouldBe(("Merge refused: conflict", Conflicts("task/S-1.a", "x.cs", "y.cs")));
        _r.Tip(Story).ShouldBe(story);
        _r.SuiteRuns.ShouldBeEmpty();
    }

    [Fact]
    public void M4_failed_tests_refuse_naming_them()
    {
        StoryBranch();
        var story = _r.Tip(Story);
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Suite(FailTwo);

        Refused();

        Finding().ShouldBe(("Merge refused: tests-failed", Failed("task/S-1.a", "Ns.First", "Ns.Second")));
        _r.Tip(Story).ShouldBe(story);
    }

    [Theory]
    [InlineData("Write-Output 'done'", "exit code 0 without a test result", "done")]
    [InlineData("Write-Output 'total: 0'", "exit code 0 without a test result", "total: 0")]
    [InlineData("Write-Output 'Discovered:  Lost (0 test cases)'; Write-Output 'total: 3'",
        "tests were not found: a test project lost test discovery", "Discovered:  Lost (0 test cases)")]
    [InlineData("Write-Output 'a.cs(1,1): error CS1002'; Write-Output 'Build FAILED.'; exit 1",
        "exit code 1 without a test result", "a.cs(1,1): error CS1002\nBuild FAILED.")]
    [InlineData("exit 134", "exit code 134 without a test result", null)]
    [InlineData("Start-Sleep 120", "time limit of 5s reached", null)]
    public void M5_a_run_without_test_results_refuses_with_the_reason(string body, string why, string? detail)
    {
        StoryBranch();
        var story = _r.Tip(Story);
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Suite(body);

        Refused("S-1.a", body.StartsWith("Start-Sleep", StringComparison.Ordinal) ? ["-SuiteLimitSeconds", "5"] : []);

        Finding().ShouldBe(("Merge refused: no-test-results", detail is null ? NoResults(why) : NoResults(why, detail)));
        _r.Tip(Story).ShouldBe(story);
    }

    // The first merge waits in the suite until the second is seen waiting for the lock.
    private ((int Exit, string Out, string Err) First, (int Exit, string Out, string Err) Second) Together(string after = StoryMergeRepo.Pass)
    {
        _r.SuiteBlocksFirstRun(after);
        var first = _r.StartMerge("task/S-1.a");
        _r.WaitForSuite(first);
        var second = _r.StartMerge("task/S-1.b");
        second.WaitForLock();
        _r.Release();
        return (first.Wait(), second.Wait());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void M6_two_merges_at_once_both_end_in_the_branch(bool storyExists)
    {
        if (storyExists) StoryBranch();
        var a = _r.Task("S-1.a", ("a.cs", "a\n"));
        var b = _r.Task("S-1.b", ("b.cs", "b\n"));

        var (first, second) = Together();

        StoryMergeRepo.MergeCommit(first.Out);
        StoryMergeRepo.MergeCommit(second.Out);
        _r.Contains(Story, a).ShouldBeTrue();
        _r.Contains(Story, b).ShouldBeTrue();
        _r.SuiteRuns.Count.ShouldBe(2);
        _r.SuiteRuns[1].ShouldContain("a.cs");
        _r.SuiteRuns[1].ShouldContain("b.cs");
        _r.SuiteLog.Select(l => l.Split('|')[0]).ShouldBe(["start", "end", "start", "end"]);
    }

    [Fact]
    public void M7_of_two_conflicting_merges_one_wins()
    {
        var a = _r.Task("S-1.a", ("x.cs", "a\n"));
        _r.Task("S-1.b", ("x.cs", "b\n"));

        var (first, second) = Together();

        var commit = StoryMergeRepo.MergeCommit(first.Out);
        second.Exit.ShouldBe(0, second.Err);
        second.Out.ShouldBeEmpty();
        Finding("S-1.b").ShouldBe(("Merge refused: conflict", Conflicts("task/S-1.b", "x.cs")));
        _r.Tip(Story).ShouldBe(commit);
        _r.Contains(Story, a).ShouldBeTrue();
    }

    [Fact]
    public void M8_the_second_of_two_merges_green_alone_and_red_together_is_refused()
    {
        _r.Task("S-1.a", ("a.cs", "a\n"));
        var b = _r.Task("S-1.b", ("b.cs", "b\n"));

        var (first, second) = Together("if ((Test-Path a.cs) -and (Test-Path b.cs)) { Write-Output 'failed Ns.Both'; Write-Output 'total: 1'; exit 2 }\n" + StoryMergeRepo.Pass);

        var commit = StoryMergeRepo.MergeCommit(first.Out);
        second.Out.ShouldBeEmpty();
        Finding("S-1.b").ShouldBe(("Merge refused: tests-failed", Failed("task/S-1.b", "Ns.Both")));
        _r.Tip(Story).ShouldBe(commit);
        _r.Contains(Story, b).ShouldBeFalse();
    }

    [Theory]
    [InlineData("clean", false)]
    [InlineData("conflict", false)]
    [InlineData("failing", false)]
    [InlineData("no-results", true)]
    public void M9_main_the_remote_and_the_main_checkout_are_unchanged(string row, bool otherBranch)
    {
        StoryBranch();
        if (row == "conflict") _r.Commit(Story, ("x.cs", "story\n"));
        _r.Task("S-1.a", ("x.cs", "task\n"));
        _r.Git("fetch", "-q", "origin");
        if (row == "failing") _r.Suite(FailTwo);
        if (row == "no-results") _r.Suite("exit 1");
        if (otherBranch) _r.Git("checkout", "-q", "-b", "other");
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

        var (exit, _, error) = _r.Merge("S-1.a");

        exit.ShouldBe(0, error);
        Snapshot().ShouldBe(before);
    }

    [Fact]
    public void M10_a_story_branch_moved_during_the_run_refuses_and_keeps_the_other_commit()
    {
        StoryBranch();
        var tip = _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Suite($"$foreign = git -C '{_r.Repo}' commit-tree '{Story}^{{tree}}' -p '{Story}' -m foreign\n"
            + $"git -C '{_r.Repo}' update-ref 'refs/heads/{Story}' $foreign\n" + StoryMergeRepo.Pass);

        Refused();

        Finding().ShouldBe(("Merge refused: branch-unavailable",
            $"The story branch could not be moved to take task/S-1.a:\nthe story branch {Story} changed during the merge"));
        _r.Git("log", "-1", "--format=%s", Story).ShouldBe("foreign");
        _r.Contains(Story, tip).ShouldBeFalse();
    }

    [Fact]
    public void M11_a_story_branch_checked_out_elsewhere_refuses_naming_the_worktree()
    {
        StoryBranch();
        var story = _r.Tip(Story);
        _r.Task("S-1.a", ("a.cs", "a\n"));
        var checkout = Path.Combine(_r.WorktreeRoot, "S-1");
        _r.Git("worktree", "add", "-q", checkout, Story);

        Refused();

        var (title, text) = Finding();
        title.ShouldBe("Merge refused: branch-unavailable");
        text.ShouldStartWith($"The story branch could not be moved to take task/S-1.a:\nthe story branch {Story} is checked out in ");
        text.ShouldEndWith("/agents/worktrees/S-1");
        _r.Tip(Story).ShouldBe(story);
        StoryMergeRepo.GitIn(checkout, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe(Story);
        StoryMergeRepo.GitIn(checkout, "status", "--porcelain").ShouldBeEmpty();
    }

    [Fact]
    public void M12_a_merge_killed_in_the_suite_is_finished_by_retry()
    {
        StoryBranch();
        var tip = _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.SuiteBlocksFirstRun();
        var run = _r.StartMerge("task/S-1.a");
        _r.WaitForSuite(run);
        run.Kill();
        Directory.Exists(_r.Throwaway()).ShouldBeTrue();
        var merges = _r.Git("rev-list", "--count", "--merges", Story);

        var commit = _r.Merged("S-1.a", "-Retry", "-LockWaitSeconds", "20");

        _r.Tip(Story).ShouldBe(commit);
        _r.Contains(Story, tip).ShouldBeTrue();
        merges.ShouldBe("0");
        _r.Git("rev-list", "--count", "--merges", Story).ShouldBe("1");
        Directory.Exists(_r.Throwaway()).ShouldBeFalse();
    }

    [Fact]
    public void M13_retry_of_a_completed_merge_prints_the_commit_that_brought_the_task_in()
    {
        StoryBranch();
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Task("S-1.b", ("b.cs", "b\n"));
        var first = _r.Merged("S-1.a");
        var later = _r.Merged("S-1.b");

        _r.Merged("S-1.a", "-Retry").ShouldBe(first);

        _r.Tip(Story).ShouldBe(later);
        _r.SuiteRuns.Count.ShouldBe(2);
    }

    [Fact]
    public void M14_retry_with_unchanged_tips_returns_the_recorded_refusal()
    {
        StoryBranch();
        var story = _r.Tip(Story);
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Suite(FailTwo);
        Refused();
        var recorded = Finding();
        _r.Suite(StoryMergeRepo.Pass);

        Refused("S-1.a", "-Retry");

        Finding().ShouldBe(recorded);
        _r.SuiteRuns.Count.ShouldBe(1);
        _r.Tip(Story).ShouldBe(story);
    }

    [Theory]
    [InlineData("task/S-1.a", true)]
    [InlineData(Story, true)]
    [InlineData("main", false)]
    public void M15_retry_after_a_tip_moved_runs_a_new_merge(string moved, bool storyExists)
    {
        if (storyExists) StoryBranch();
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Suite(FailTwo);
        Refused();
        _r.Commit(moved, ("more.cs", "more\n"));
        _r.Suite(StoryMergeRepo.Pass);

        var commit = _r.Merged("S-1.a", "-Retry");

        _r.Tip(Story).ShouldBe(commit);
        _r.SuiteRuns.Count.ShouldBe(2);
        NoFinding();
    }

    [Fact]
    public void M16_a_merge_that_succeeds_leaves_no_older_reason()
    {
        StoryBranch();
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Suite(FailTwo);
        Refused();
        _r.Commit("task/S-1.a", ("a.cs", "fixed\n"));
        _r.Suite(StoryMergeRepo.Pass);

        _r.Merged("S-1.a");

        NoFinding();
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("lock-retry")]
    [InlineData("worktree")]
    public void M17_a_lock_or_git_failure_gives_no_verdict(string row)
    {
        StoryBranch();
        var story = _r.Tip(Story);
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Suite(FailTwo);
        Refused();
        _r.Suite(StoryMergeRepo.Pass);
        if (row == "lock-retry") _r.Commit("task/S-1.a", ("a.cs", "again\n"));

        (int Exit, string Out, string Err) result;
        if (row == "worktree")
        {
            // A file where the worktree root must be: `git worktree add` cannot create the folder.
            var blocked = Path.Combine(_r.Control, "blocked");
            File.WriteAllText(blocked, "");
            result = _r.StartMerge("task/S-1.a", worktreeRoot: blocked).Wait();
        }
        else
        {
            using var held = HoldLock();
            result = _r.Merge("S-1.a", row == "lock-retry" ? ["-Retry", "-LockWaitSeconds", "2"] : ["-LockWaitSeconds", "2"]);
        }

        result.Exit.ShouldNotBe(0);
        result.Out.ShouldBeEmpty();
        result.Err.ShouldContain(row == "worktree" ? "git worktree add" : "story merge lock for S-1 not obtained in 2s");
        NoFinding();
        _r.Tip(Story).ShouldBe(story);
        _r.SuiteRuns.Count.ShouldBe(1);
    }

    private const int SuiteOutputLimit = 8388608;

    // Writes `bytes` bytes to the stream in one call; `head` is their start.
    private static string Flood(string stream, int bytes, string head) => $$"""
        $out = [Console]::OpenStandard{{stream}}()
        $data = [byte[]]::new({{bytes}})
        [Array]::Fill($data, [byte]46)
        # Short lines: the output rules scan line by line.
        for ($i = 9; $i -lt $data.Length; $i += 10) { $data[$i] = 10 }
        $head = [Text.Encoding]::ASCII.GetBytes("{{head}}")
        [Array]::Copy($head, $data, $head.Length)
        $out.Write($data, 0, $data.Length)
        $out.Flush()
        """;

    [Theory]
    [InlineData("total: 1`n", "")]
    [InlineData("failed Ns.First (3ms)`ntotal: 1`n", "\nNs.First")]
    public void A_suite_that_writes_past_the_output_limit_of_run_tests_is_stopped_and_refused(string head, string failed)
    {
        _r.Task("S-1.a", ("a.cs", "a\n"));
        StoryBranch();
        var tip = _r.Tip(Story);
        _r.Suite(Flood("Output", SuiteOutputLimit + 1, head) + "\nStart-Sleep -Seconds 600");
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Refused();

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(2));
        Finding().Text.ShouldBe(NoResults($"the suite wrote more than {SuiteOutputLimit} bytes to stdout") + failed);
        _r.Tip(Story).ShouldBe(tip);
    }

    [Theory]
    [InlineData("Output", SuiteOutputLimit)]
    [InlineData("Error", SuiteOutputLimit + 1)]
    public void A_passing_suite_with_exactly_the_limit_on_stdout_or_more_than_it_on_stderr_merges(string stream, int bytes)
    {
        _r.Task("S-1.a", ("a.cs", "a\n"));
        StoryBranch();
        var total = stream == "Output" ? "" : "\nWrite-Output 'total: 1'";
        _r.Suite(Flood(stream, bytes, "total: 1`n") + total);

        var merged = _r.Merged("S-1.a");

        _r.Tip(Story).ShouldBe(merged);
    }

    private FileStream HoldLock() => new(Path.Combine(_r.LockFolder, "S-1.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    [Fact]
    public void M18_awkward_file_names_read_back_exactly()
    {
        string[] names = ["$(x).cs", "a b.cs", "\u00e9.cs"];
        _r.Branch(Story);
        _r.Commit(Story, names.Select(n => (n, "story\n")).ToArray());
        _r.Task("S-1.a", names.Select(n => (n, "task\n")).ToArray());

        Refused();

        Finding().ShouldBe(("Merge refused: conflict", Conflicts("task/S-1.a", names)));
    }

    [Fact]
    public void M18_awkward_test_names_and_a_long_list_stay_one_json_finding()
    {
        StoryBranch();
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Suite("""
            Write-Output 'failed Ns.Quoted<T>("q \ é $(x)") (3ms)'
            1..499 | ForEach-Object { Write-Output "failed Ns.Test$_ (1ms)" }
            Write-Output 'total: 500'
            exit 2
            """);

        Refused();

        string[] shown = ["Ns.Quoted<T>(\"q \\ \u00e9 $(x)\")", .. Enumerable.Range(1, 19).Select(i => "Ns.Test" + i), "and 480 more"];
        Finding().ShouldBe(("Merge refused: tests-failed", Failed("task/S-1.a", shown)));
    }

    [Fact]
    public void M19_stories_with_similar_ids_do_not_share_a_lock_or_a_worktree()
    {
        const string Other = "agents/worktrees/S-10";
        var a = _r.Task("S-1.a", ("a.cs", "a\n"));
        var ten = _r.Task("S-10.a", ("ten.cs", "ten\n"));
        _r.SuiteBlocksFirstRun();
        var other = _r.StartMerge("task/S-10.a", Other);
        _r.WaitForSuite(other);
        StoryMergeRepo.Write(_r.Throwaway("S-10"), "work.txt", "work");

        _r.Merged("S-1.a", "-LockWaitSeconds", "5");

        File.ReadAllText(Path.Combine(_r.Throwaway("S-10"), "work.txt")).ShouldBe("work");
        _r.Release();
        var result = other.Wait();
        StoryMergeRepo.MergeCommit(result.Out);
        (_r.Contains(Story, a), _r.Contains(Story, ten), _r.Contains(Other, a), _r.Contains(Other, ten)).ShouldBe((true, false, false, true));
    }

    [Theory]
    [InlineData("-x", Story, "main")]
    [InlineData("task/a..b", Story, "main")]
    [InlineData("task/a b", Story, "main")]
    [InlineData("task/a;b", Story, "main")]
    [InlineData("task/S-1.a", "-x", "main")]
    [InlineData("task/S-1.a", "agents/a..b", "main")]
    [InlineData("task/S-1.a", "agents/S 1", "main")]
    [InlineData("task/S-1.a", "agents/S;1", "main")]
    [InlineData("task/S-1.a", Story, "-x")]
    [InlineData("task/S-1.a", Story, "a..b")]
    [InlineData("task/S-1.a", Story, "a b")]
    [InlineData("task/S-1.a", Story, "a;b")]
    public void M20_a_bad_name_is_refused_before_any_write(string task, string story, string @base)
    {
        _r.Task("S-1.a", ("a.cs", "a\n"));
        var refs = _r.Git("for-each-ref");

        var (exit, output, _) = _r.StartMerge(task, story, @base).Wait();

        exit.ShouldNotBe(0);
        output.ShouldBeEmpty();
        _r.Git("for-each-ref").ShouldBe(refs);
        Directory.Exists(_r.WorktreeRoot).ShouldBeFalse();
        Directory.Exists(_r.LockFolder).ShouldBeFalse();
    }

    [Fact]
    public void M21_a_task_without_commits_creates_the_story_branch_at_main()
    {
        _r.Branch("task/S-1.a");
        var main = _r.Tip("main");

        _r.Merged("S-1.a").ShouldBe(main);

        _r.Tip(Story).ShouldBe(main);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void M22_a_dirty_or_locked_throwaway_does_not_change_the_result(bool openFile)
    {
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.Task("S-1.b", ("b.cs", "b\n"));
        _r.SuiteBlocksFirstRun("Set-Content x.cs 'changed'; Set-Content untracked.txt 'u'\n" + StoryMergeRepo.Pass);
        var run = _r.StartMerge("task/S-1.a");
        _r.WaitForSuite(run);
        var held = openFile ? new FileStream(Path.Combine(_r.Throwaway(), "y.cs"), FileMode.Open, FileAccess.Read, FileShare.None) : null;
        _r.Release();

        var (exit, output, error) = run.Wait();
        held?.Dispose();

        exit.ShouldBe(0, error);
        _r.Tip(Story).ShouldBe(StoryMergeRepo.MergeCommit(output));
        _r.Merged("S-1.b");
        Directory.Exists(_r.Throwaway()).ShouldBeFalse();
    }

    [Fact]
    public void M23_retry_returns_a_current_record_while_the_lock_is_held()
    {
        StoryBranch();
        var story = _r.Tip(Story);
        _r.Task("S-1.b", ("b.cs", "b\n"));
        _r.Suite(FailTwo);
        Refused("S-1.b");
        using var held = HoldLock();

        Refused("S-1.b", "-Retry", "-LockWaitSeconds", "2");

        Finding("S-1.b").ShouldBe(("Merge refused: tests-failed", Failed("task/S-1.b", "Ns.First", "Ns.Second")));
        _r.SuiteRuns.Count.ShouldBe(1);
        _r.Tip(Story).ShouldBe(story);
    }

    [Fact]
    public void M24_retry_checks_the_record_again_once_it_holds_the_lock()
    {
        StoryBranch();
        var story = _r.Tip(Story);
        _r.Task("S-1.b", ("b.cs", "b\n"));
        _r.SuiteBlocksFirstRun(FailTwo);
        var first = _r.StartMerge("task/S-1.b");
        _r.WaitForSuite(first);
        var retry = _r.StartMerge("task/S-1.b", extra: ["-Retry"]);
        retry.WaitForLock();
        _r.Release();

        foreach (var (exit, output, error) in new[] { first.Wait(), retry.Wait() })
        {
            exit.ShouldBe(0, error);
            output.ShouldBeEmpty();
        }

        Finding("S-1.b").ShouldBe(("Merge refused: tests-failed", Failed("task/S-1.b", "Ns.First", "Ns.Second")));
        _r.SuiteRuns.Count.ShouldBe(1);
        _r.Tip(Story).ShouldBe(story);
    }

    [Fact]
    public void M25_a_commit_made_during_a_failing_run_gets_a_new_merge_on_retry()
    {
        StoryBranch();
        _r.Task("S-1.a", ("a.cs", "a\n"));
        _r.SuiteBlocksFirstRun(FailTwo);
        var run = _r.StartMerge("task/S-1.a");
        _r.WaitForSuite(run);
        var fix = _r.Commit("task/S-1.a", ("fix.cs", "fix\n"));
        _r.Release();
        run.Wait().Exit.ShouldBe(0);
        _r.Suite(StoryMergeRepo.Pass);

        var commit = _r.Merged("S-1.a", "-Retry");

        _r.Tip(Story).ShouldBe(commit);
        _r.Contains(Story, fix).ShouldBeTrue();
        _r.SuiteRuns.Count.ShouldBe(2);
    }

    [Fact]
    public void M26_a_commit_made_after_the_tips_were_read_is_not_merged()
    {
        StoryBranch();
        var tip = _r.Task("S-1.a", ("a.cs", "a\n"));
        var late = _r.Git("commit-tree", tip + "^{tree}", "-p", tip, "-m", "late");
        // Adding the throwaway worktree runs this hook, between the reading of the tips and the merge.
        _r.Hook("post-checkout", $"git update-ref refs/heads/task/S-1.a {late}");

        _r.Merged("S-1.a");

        _r.Tip("task/S-1.a").ShouldBe(late);
        _r.Contains(Story, tip).ShouldBeTrue();
        _r.Contains(Story, late).ShouldBeFalse();
    }

    [Fact]
    public void M27_a_merge_prints_its_own_commit_when_the_story_branch_moves_at_once()
    {
        StoryBranch();
        var tip = _r.Task("S-1.a", ("a.cs", "a\n"));
        var foreign = _r.Git("commit-tree", Story + "^{tree}", "-p", Story, "-m", "foreign");
        var once = Path.Combine(_r.Control, "moved").Replace('\\', '/');
        _r.Hook("reference-transaction", $"""
            [ "$1" = committed ] && grep -q 'refs/heads/{Story}$' && [ ! -f '{once}' ] || exit 0
            : > '{once}'
            git update-ref refs/heads/{Story} {foreign}
            """.ReplaceLineEndings("\n"));

        var commit = _r.Merged("S-1.a");

        _r.Tip(Story).ShouldBe(foreign);
        commit.ShouldNotBe(foreign);
        _r.Git("rev-parse", commit + "^2").ShouldBe(tip);
    }

    [Fact]
    public void M28_a_conflict_that_rerere_would_resolve_still_refuses()
    {
        _r.Branch(Story);
        var story = _r.Commit(Story, ("x.cs", "story\n"));
        _r.Task("S-1.a", ("x.cs", "task\n"));
        _r.RecordResolution(Story, "task/S-1.a", "x.cs", "both\n");

        Refused();

        Finding().ShouldBe(("Merge refused: conflict", Conflicts("task/S-1.a", "x.cs")));
        _r.Tip(Story).ShouldBe(story);
    }
}
