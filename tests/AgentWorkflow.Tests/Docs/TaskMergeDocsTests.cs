using AgentWorkflow.Application.Flows;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Flows;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// What the guides and role prompts say about task merges into the story branch.
public sealed class TaskMergeDocsTests
{
    private const string RepoWorkflow = ".agents/repo-workflow.md";
    private const string PluginDocs = "samples/claude-code/plugin/docs/";

    private static string Read(string relative) => File.ReadAllText(Path.Combine(SourceTree.Root, relative)).ReplaceLineEndings("\n");

    private static string[] Lines(string relative) => Read(relative).Split('\n');

    private static string LineWith(string relative, params string[] terms) =>
        Lines(relative).Where(l => terms.All(t => l.Contains(t, StringComparison.Ordinal))).ShouldHaveSingleItem($"{relative}: {string.Join(", ", terms)}");

    // D1
    [Fact]
    public void Guides_name_the_merge_path_of_the_loaded_workflow()
    {
        var task = WorkflowExportTests.Document(Path.Combine(SourceTree.Root, "samples", "agentworkflow.workflow.yaml")).Types.Single(t => t.Name == "task");
        ExportMove Move(string state, string trigger) => task.States.Single(s => s.Name == state).Moves.Single(m => m.Trigger == trigger);

        var merging = Move("in-review", "approved").To!;
        var done = Move(merging, "merged").To!;
        var refused = Move(merging, "merge-refused").To!;
        var retry = Move(merging, "merge-retried").Trigger;
        Move("backlog", "submitted-light").To.ShouldBe(merging);

        LineWith(RepoWorkflow, "Task path:", "`approved`", "`submitted-light`", $"`{merging}`", $"`{done}`", $"`{refused}`");
        Read(RepoWorkflow).ShouldContain($"`{retry}`");

        // Other pages use `approved` for other sample workflows, so only the role prompts and lines naming `submitted-light` are read for it.
        var straightToDone = ShippedDocs.Files()
            .SelectMany(f => Lines(f).Select(l => (File: f, Text: l)))
            .Where(l => (l.Text.Contains("submitted-light", StringComparison.Ordinal)
                    || (l.File.StartsWith(".agents/", StringComparison.Ordinal) && l.Text.Contains("`approved`", StringComparison.Ordinal)))
                && l.Text.Contains($"`{done}`", StringComparison.Ordinal)
                && !l.Text.Contains($"`{merging}`", StringComparison.Ordinal))
            .ToList();
        straightToDone.ShouldBeEmpty();

        // Action blocks name the target on a line of its own.
        var blockTargets = ShippedDocs.Files()
            .SelectMany(f => Lines(f)
                .Select((line, at) => (File: f, Line: line, At: at))
                .Where(l => l.Line.Trim() == "submitted-light:")
                .SelectMany(l => Lines(f).Skip(l.At + 1)
                    .TakeWhile(next => next.StartsWith(' '))
                    .Where(next => next.Trim().StartsWith("to:", StringComparison.Ordinal))
                    .Select(next => $"{l.File}: {next.Trim()}")))
            .ToList();
        blockTargets.ShouldNotBeEmpty();
        blockTargets.ShouldAllBe(t => t.EndsWith($"to: {merging}", StringComparison.Ordinal));

        var copies = ShippedDocs.Files()
            .Where(f => f.StartsWith(PluginDocs, StringComparison.Ordinal))
            .Select(f => (Copy: f, Source: "docs/" + f[PluginDocs.Length..]))
            .ToList();
        copies.ShouldNotBeEmpty();
        foreach (var (copy, source) in copies) Read(copy).ShouldBe(Read(source), copy);
    }

    // D2
    [Fact]
    public void Dev_prompt_covers_conflicts_refused_claims_and_the_one_hand_merge()
    {
        const string Prompt = ".agents/dev.md";

        LineWith(Prompt, "conflict markers", "story branch", "`main`", "commit", "submit");
        LineWith(Prompt, "uncommitted", "names the files", "claim again");
        var check = LineWith(Prompt, "before `landed`", "`task/<story id>.*`", "`task/<story id>-T*`", "`agents/worktrees/<story id>`",
            "only", "`done`", "`obsolete`");
        var create = check.IndexOf("git branch agents/worktrees/<story id> main", StringComparison.Ordinal);
        create.ShouldBeGreaterThanOrEqualTo(0);
        create.ShouldBeLessThan(check.IndexOf("git branch --list", StringComparison.Ordinal), "the list command fails without the story branch");
        LineWith(Prompt, "task claim opens", "worktree");
        LineWith(Prompt, "by hand", "only exception", "`merging`");
        Lines(Prompt).Where(l => l.Contains("merge the task branches", StringComparison.OrdinalIgnoreCase)).ShouldBeEmpty();
    }

    [Fact]
    public void Dev_landing_check_merges_the_fix_branch_of_a_fixed_finding_only()
    {
        var finding = WorkflowExportTests.Document(Path.Combine(SourceTree.Root, "samples", "agentworkflow.workflow.yaml")).Types.Single(t => t.Name == "finding");
        var open = finding.States.Single(s => s.Name == "open");
        var fixedState = open.Moves.Single(m => m.Trigger == "fixed").To;
        var declined = open.Moves.Single(m => m.Trigger == "wont-fix").To;

        var check = LineWith(".agents/dev.md", "before `landed`", "`task/<story id>.*`");

        check.ShouldContain("task and finding-fix branches");
        check.ShouldContain("`get_item(<id>)`");
        check.ShouldContain($"only if it is a task in `done` or a finding in `{fixedState}`");
        check.ShouldContain($"Never merge the branch of an `obsolete` task or a `{declined}` finding");
    }

    // D3
    [Fact]
    public void Prompts_and_guides_say_what_a_long_or_lost_call_leaves_behind()
    {
        LineWith(".agents/code-reviewer.md", "`approved` starts the merge", "as long as a full test run");
        LineWith(RepoWorkflow, "claim that merges older done tasks", "as long as a full test run", "claim the same task again");
        LineWith(RepoWorkflow, "left in `merging`", "`merge-retried`");
        LineWith(RepoWorkflow, "lock not obtained", "claim again later");
        LineWith(RepoWorkflow, "`plan-pending`", "wait", "operator", "`aw resolve-plan <plan id> adopt`", "`merge-retried` again", "`discard`");
        LineWith("docs/user-guide.md", "cancelled", "`after` commands", "leaves the plan open");
    }
}
