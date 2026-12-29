using System.Diagnostics;
using Shouldly;
namespace AgentWorkflow.Core.Tests;

// The repo is the worktree (HostLayout path ".") so the claim steps find the branch and worktree already open. The task scope gate on a real temp git repo and the shipped samples: submit diffs `main...HEAD`, so the claim history cannot empty the changed-file set.
public sealed class ScopeBaseFlowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    public static TheoryData<string> SampleNames => new("agentworkflow.workflow.yaml", "agentworkflow.dogfood.workflow.yaml");

    private static string SamplesDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "features"))) return Path.Combine(d.FullName, "samples");
        throw new DirectoryNotFoundException("samples not found above the test binary");
    }

    private static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false" }.Concat(args)) psi.ArgumentList.Add(a);
        psi.Environment["GIT_AUTHOR_DATE"] = "2030-01-01T00:00:00Z";
        psi.Environment["GIT_COMMITTER_DATE"] = "2030-01-01T00:00:00Z";
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, error);
        return output.Trim();
    }

    private static void Commit(string worktree, string file, string? text = null)
    {
        var full = Path.Combine(worktree, file);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text ?? file);
        Git(worktree, "add", "-A");
        Git(worktree, "commit", "-q", "-m", file);
    }

    // One repo, `main` plus a task branch checked out in `wt`; task T-1 scope src/**, T-2 scope the docs path-set, story S-1 in progress.
    private sealed class Rig(string sample, Dictionary<string, string[]>? dependsOn = null)
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("scope-base").FullName;
        public string Wt => Path.Combine(Root, "wt");
        public PlanningEngine Engine { get; private set; } = null!;
        public InMemoryStateStore Store { get; } = new();

        public Rig Init()
        {
            Directory.CreateDirectory(Wt);
            Git(Wt, "init", "-q", "-b", "main");
            Commit(Wt, "README.md");
            Git(Wt, "checkout", "-q", "-b", "task/T-1");
            Git(Wt, "branch", "task/T-2");
            var clock = new FixedClock();
            var samples = SamplesDir();
            var catalog = SampleRepo.Catalog(new HostLayout(Wt, PathPattern: "."), SampleRepo.PassingChecks);
            var loaded = new ProductYamlLoader(
                [catalog, new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
                 new LeaseCommands(clock), new ActivityCriteriaCommands(clock), new LinkCommands(), new ScopeCommands(),
                 new HierarchyCommands(), new GateCommands()],
                schemaRoot: samples).LoadCombined(File.ReadAllText(Path.Combine(samples, sample)));
            loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
            var def = loaded.Value!;
            Store.Seed(new ItemSnapshot("S-1", "in-progress", D((HierarchyFields.Type, "story")), 0));
            foreach (var (id, scope) in new[] { ("T-1", "src/**"), ("T-2", "docs/**/*.md"), ("T-3", "src/**") })
            {
                var fields = D((HierarchyFields.Type, "task"), (HierarchyFields.Parent, "S-1"), ("scope", new List<object?> { scope }));
                if (dependsOn is not null && dependsOn.TryGetValue(id, out var deps))
                    fields[Relations.Key] = new Dictionary<string, object?> { ["depends-on"] = deps.Cast<object?>().ToList() };
                var satisfied = dependsOn is not null && dependsOn.Values.Any(v => v.Contains(id));
                Store.Seed(new ItemSnapshot(id, satisfied ? "done" : "backlog", fields, 0));
            }
            Engine = EngineRig.Create(Store, def.Registry, def.Actions, def.ToEngineOptions(clock));
            return this;
        }

        public Task<Outcome<FireResult>> Fire(string trigger, string id = "T-1") =>
            Engine.Fire(new Event("submit", id, "dev", D(("trigger", trigger), ("actor", "dev"), ("output", D()))), Ct);

        public async Task Ok(string trigger, string id = "T-1")
        {
            var r = await Fire(trigger, id);
            r.IsOk.ShouldBeTrue($"{trigger} {id}: {r.Violation?.Code}: {r.Violation?.Message}");
        }

        public async Task Refused(string file, string trigger = "submitted", string id = "T-1")
        {
            var before = await Store.Get(id, Ct);
            var r = await Fire(trigger, id);
            r.IsOk.ShouldBeFalse();
            r.Violation!.Code.ShouldBe("out-of-scope-files");
            r.Violation.Message.ShouldContain(file);
            var after = await Store.Get(id, Ct);
            (after!.State, after.Token).ShouldBe((before!.State, before.Token));
        }

        public async Task Accepted(string trigger = "submitted", string id = "T-1")
        {
            await Ok(trigger, id);
            (await Store.Get(id, Ct))!.State.ShouldBe(trigger == "submitted" ? "in-review" : "done");
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static Rig Make(string sample, Dictionary<string, string[]>? dependsOn = null) => new Rig(sample, dependsOn).Init();

    // TC-R1, TC-R2, TC-R3
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_reclaim_after_an_out_of_scope_commit_does_not_hide_it(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "src/a.cs");
        await rig.Ok("claim");
        Commit(rig.Wt, "other/x.txt");
        await rig.Ok("claim");

        Git(rig.Wt, "diff", "--name-only", "main...HEAD").Replace("\r", "").Split('\n').Order().ShouldBe(["other/x.txt", "src/a.cs"]);
        await rig.Refused("other/x.txt");
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_reclaim_before_a_docs_task_submits_light_still_names_the_out_of_scope_file(string sample)
    {
        var rig = Make(sample);
        Git(rig.Wt, "checkout", "-q", "task/T-2");
        await rig.Ok("claim", "T-2");
        Commit(rig.Wt, "elsewhere/y.txt");
        await rig.Ok("claim", "T-2");

        await rig.Refused("elsewhere/y.txt", "submitted-light", "T-2");
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task In_scope_commits_are_accepted(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "src/a.cs");

        await rig.Accepted();
    }

    // TC-B1: main moves on, the task is not rebased.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task Main_advancing_past_the_fork_point_is_not_counted(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "src/a.cs");
        Git(rig.Wt, "checkout", "-q", "main");
        Commit(rig.Wt, "M/main-only.txt");
        Git(rig.Wt, "checkout", "-q", "task/T-1");

        await rig.Accepted();
    }

    // TC-B2: rebase onto newer main keeps counting the task's commits.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_rebase_onto_newer_main_keeps_the_out_of_scope_commit_visible(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "other/x.txt");
        Git(rig.Wt, "checkout", "-q", "main");
        Commit(rig.Wt, "M/main-only.txt");
        Git(rig.Wt, "checkout", "-q", "task/T-1");
        Git(rig.Wt, "rebase", "-q", "main");

        await rig.Refused("other/x.txt");
    }

    // TC-B3: main merged into the task branch.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task Main_merged_into_the_branch_is_not_counted_but_the_task_files_are(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "other/x.txt");
        Git(rig.Wt, "checkout", "-q", "main");
        Commit(rig.Wt, "M/main-only.txt");
        Git(rig.Wt, "checkout", "-q", "task/T-1");
        Git(rig.Wt, "merge", "-q", "--no-edit", "main");

        var r = await rig.Fire("submitted");

        r.Violation!.Message.ShouldContain("other/x.txt");
        r.Violation.Message.ShouldNotContain("M/main-only.txt");
    }

    // TC-S1/S2/S3: a sibling that landed on main is excluded; one still in the history is counted.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_landed_sibling_is_excluded_and_an_unlanded_one_is_counted(string sample)
    {
        var rig = Make(sample);
        Git(rig.Wt, "checkout", "-q", "main");
        Commit(rig.Wt, "sibling/F.txt");
        Git(rig.Wt, "checkout", "-q", "task/T-1");
        Git(rig.Wt, "rebase", "-q", "main");
        await rig.Ok("claim");
        Commit(rig.Wt, "src/a.cs");
        await rig.Accepted();

        var other = Make(sample);
        Commit(other.Wt, "sibling/F.txt");
        await other.Ok("claim");
        await other.Refused("sibling/F.txt");
    }

    // TC-X1: force-reset erases the out-of-scope commit from the branch.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_reset_branch_holds_only_the_commits_made_after_it(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "other/x.txt");
        Git(rig.Wt, "reset", "-q", "--hard", "main");
        Commit(rig.Wt, "src/a.cs");

        await rig.Accepted();
        File.Exists(Path.Combine(rig.Wt, "other", "x.txt")).ShouldBeFalse();
    }

    // TC-X2: reset to a commit older than the fork point.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_reset_to_before_the_fork_point_does_not_count_mains_later_commits(string sample)
    {
        var rig = Make(sample);
        var older = Git(rig.Wt, "rev-parse", "HEAD");
        Git(rig.Wt, "checkout", "-q", "main");
        Commit(rig.Wt, "M/later.txt");
        Git(rig.Wt, "checkout", "-q", "task/T-1");
        await rig.Ok("claim");
        Git(rig.Wt, "reset", "-q", "--hard", older);
        Commit(rig.Wt, "src/a.cs");

        Git(rig.Wt, "diff", "--name-only", "main...HEAD").ShouldBe("src/a.cs");
        await rig.Accepted();
    }

    // A tag or ref named `main` must not shadow the branch: the catalog diffs `refs/heads/<base>`, so the gate still sees the offender.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_tag_named_main_does_not_empty_the_changed_files(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "other/x.txt");
        Git(rig.Wt, "tag", "main", "HEAD");

        await rig.Refused("other/x.txt");
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_ref_named_main_under_refs_does_not_empty_the_changed_files(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "other/x.txt");
        Git(rig.Wt, "update-ref", "refs/main", "HEAD");

        await rig.Refused("other/x.txt");
    }

    // TC-X3/X4/X5: renames list both paths; deletions are listed.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_move_of_an_out_of_scope_file_into_scope_names_the_old_path(string sample)
    {
        var rig = Make(sample);
        Git(rig.Wt, "checkout", "-q", "main");
        Commit(rig.Wt, "out/X.cs", string.Join('\n', Enumerable.Range(0, 40).Select(i => "line " + i)));
        Git(rig.Wt, "checkout", "-q", "task/T-1");
        Git(rig.Wt, "rebase", "-q", "main");
        await rig.Ok("claim");
        Directory.CreateDirectory(Path.Combine(rig.Wt, "src"));
        Git(rig.Wt, "mv", "out/X.cs", "src/X.cs");
        Git(rig.Wt, "commit", "-q", "-m", "move");

        await rig.Refused("out/X.cs");
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_move_inside_the_scope_is_accepted(string sample)
    {
        var rig = Make(sample);
        Git(rig.Wt, "checkout", "-q", "main");
        Commit(rig.Wt, "src/one.cs", string.Join('\n', Enumerable.Range(0, 40).Select(i => "line " + i)));
        Git(rig.Wt, "checkout", "-q", "task/T-1");
        Git(rig.Wt, "rebase", "-q", "main");
        await rig.Ok("claim");
        Git(rig.Wt, "mv", "src/one.cs", "src/two.cs");
        Git(rig.Wt, "commit", "-q", "-m", "move");

        await rig.Accepted();
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task Deleting_an_out_of_scope_file_is_refused(string sample)
    {
        var rig = Make(sample);
        Git(rig.Wt, "checkout", "-q", "main");
        Commit(rig.Wt, "out/gone.txt");
        Git(rig.Wt, "checkout", "-q", "task/T-1");
        Git(rig.Wt, "rebase", "-q", "main");
        await rig.Ok("claim");
        Git(rig.Wt, "rm", "-q", "out/gone.txt");
        Git(rig.Wt, "commit", "-q", "-m", "delete");

        await rig.Refused("out/gone.txt");
    }

    // TC-F1: no local main ref fails closed.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_repository_without_a_main_ref_refuses_the_submit(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "src/a.cs");
        Git(rig.Wt, "branch", "-m", "main", "trunk");

        var before = await rig.Store.Get("T-1", Ct);
        var r = await rig.Fire("submitted");

        r.IsOk.ShouldBeFalse();
        (await rig.Store.Get("T-1", Ct))!.State.ShouldBe(before!.State);
    }

    // TC-F3: detached HEAD at the tip.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_detached_head_is_judged_like_the_branch(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "other/x.txt");
        Git(rig.Wt, "checkout", "-q", "--detach");

        await rig.Refused("other/x.txt");
    }

    // TC-U1: the scope check reads commits only; an uncommitted file is refused by worktree-clean, not named out of scope.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task Uncommitted_edits_are_not_seen_by_the_scope_check_and_are_refused_by_the_clean_check(string sample)
    {
        var rig = Make(sample);
        await rig.Ok("claim");
        Commit(rig.Wt, "src/a.cs");
        File.WriteAllText(Path.Combine(rig.Wt, "other.txt"), "x");

        var r = await rig.Fire("submitted", "T-1");

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("worktree-clean");
        r.Violation.Code.ShouldNotBe("out-of-scope-files");
    }

    // A task that builds on depends-on siblings: T-3 (scope src/**) and T-2 (docs) depend on T-1, whose branch holds `dep/out.txt`, outside both scopes.
    private static readonly Dictionary<string, string[]> OnT1 = new() { ["T-2"] = ["T-1"], ["T-3"] = ["T-1"] };

    // `task` is claimed while its dependency has no commits of its own (the claim refuses an unlanded dependency whose id does not name the story).
    // Then task/T-1 gets the dep files and `task` either merges them or restarts from the dep tip (no merge).
    private static async Task<Rig> Stacked(string sample, string task, bool merge, params string[] depFiles)
    {
        var rig = Make(sample, OnT1);
        Git(rig.Wt, "checkout", "-q", "-B", "task/" + task, "main");
        await rig.Ok("claim", task);
        Git(rig.Wt, "checkout", "-q", "task/T-1");
        foreach (var f in depFiles) Commit(rig.Wt, f);
        if (merge)
        {
            Git(rig.Wt, "checkout", "-q", "task/" + task);
            Git(rig.Wt, "merge", "-q", "--no-edit", "task/T-1");
        }
        else Git(rig.Wt, "checkout", "-q", "-B", "task/" + task, "task/T-1");
        return rig;
    }

    // AC1: files a depends-on sibling brought in are not the task's own changes (W4, W10).
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_merged_dependency_file_outside_the_scope_is_not_counted(string sample)
    {
        var rig = await Stacked(sample, "T-3", merge: true, "dep/out.txt");
        Commit(rig.Wt, "src/a.cs");

        await rig.Accepted("submitted", "T-3");
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_merged_dependency_file_is_not_counted_on_the_light_submit(string sample)
    {
        var rig = await Stacked(sample, "T-2", merge: true, "dep/out.txt");
        Commit(rig.Wt, "docs/a.md");

        await rig.Accepted("submitted-light", "T-2");
    }

    // AC2: the task's own edit of a dependency file is counted (W5, W10).
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task Editing_a_merged_dependency_file_is_refused_naming_only_that_file(string sample)
    {
        var rig = await Stacked(sample, "T-3", merge: true, "dep/out.txt", "dep/other.txt");
        Commit(rig.Wt, "dep/out.txt", "edited by the task");
        Commit(rig.Wt, "src/a.cs");

        await rig.Refused("dep/out.txt", "submitted", "T-3");
        var message = (await rig.Fire("submitted", "T-3")).Violation!.Message;
        message.ShouldNotContain("dep/other.txt");
    }

    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task Editing_a_merged_dependency_file_is_refused_on_the_light_submit(string sample)
    {
        var rig = await Stacked(sample, "T-2", merge: true, "dep/out.txt");
        Commit(rig.Wt, "dep/out.txt", "edited by the task");
        Commit(rig.Wt, "docs/a.md");

        await rig.Refused("dep/out.txt", "submitted-light", "T-2");
    }

    // AC4 (W7): a branch cut from the dependency tip, never merged.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_branch_cut_from_the_dependency_tip_counts_only_its_own_commits(string sample)
    {
        var rig = await Stacked(sample, "T-3", merge: false, "dep/out.txt");
        Commit(rig.Wt, "src/a.cs");

        await rig.Accepted("submitted", "T-3");
    }

    // AC5 (W8): T-3 builds on T-2, which built on T-1; none of their files are T-3's.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_chain_of_dependencies_counts_only_the_last_tasks_own_files(string sample)
    {
        var rig = Make(sample, new() { ["T-3"] = ["T-2"], ["T-2"] = ["T-1"] });
        Git(rig.Wt, "checkout", "-q", "-B", "task/T-3", "main");
        await rig.Ok("claim", "T-3");
        Git(rig.Wt, "checkout", "-q", "task/T-1");
        Commit(rig.Wt, "dep/one.txt");
        Git(rig.Wt, "checkout", "-q", "-B", "task/T-2", "main");
        Git(rig.Wt, "merge", "-q", "--no-edit", "task/T-1");
        Commit(rig.Wt, "dep/two.txt");
        Git(rig.Wt, "checkout", "-q", "-B", "task/T-3", "task/T-2");
        Commit(rig.Wt, "src/a.cs");

        await rig.Accepted("submitted", "T-3");
    }

    // AC6 (W9): a merged branch that is not a depends-on target stays the task's own.
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_merged_branch_that_is_not_a_dependency_is_still_counted(string sample)
    {
        var rig = await Stacked(sample, "T-3", merge: true, "dep/out.txt");
        Git(rig.Wt, "checkout", "-q", "-B", "task/U", "main");
        Commit(rig.Wt, "other/c.txt");
        Git(rig.Wt, "checkout", "-q", "task/T-3");
        Git(rig.Wt, "merge", "-q", "--no-edit", "task/U");
        Commit(rig.Wt, "src/a.cs");

        await rig.Refused("other/c.txt", "submitted", "T-3");
    }

    // W12: a dependency branch that is gone cannot be subtracted, so its files count (fail closed).
    [Theory]
    [MemberData(nameof(SampleNames))]
    public async Task A_deleted_dependency_branch_leaves_its_files_counted(string sample)
    {
        var rig = await Stacked(sample, "T-3", merge: true, "dep/out.txt");
        Commit(rig.Wt, "src/a.cs");
        Git(rig.Wt, "branch", "-D", "task/T-1");

        await rig.Refused("dep/out.txt", "submitted", "T-3");
    }
}
