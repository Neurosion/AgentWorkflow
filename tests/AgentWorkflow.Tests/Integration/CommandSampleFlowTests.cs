using System.Text.Json;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Shouldly;

namespace AgentWorkflow.Tests.Integration;

// Feature sample 10 (commands around a story's actions) through the real server composition with a fake runner.
public sealed class CommandSampleFlowTests
{
    private const string Id = "AW-ST-1";

    private static CommandPipeline Seeded(string status = "backlog")
    {
        var p = CommandPipeline.ForFeature("10-commands").Watch(Id);
        p.Vault.Add(Id, Notes.Typed("story", status));
        return p;
    }

    [Fact]
    public async Task Claim_opens_the_worktree_and_leaves_the_item_leased_in_backlog()
    {
        await using var p = Seeded();

        await p.Claim("dev", "d1");

        var call = p.Runner.Calls.ShouldHaveSingleItem();
        call.Name.ShouldBe("open-worktree");
        call.Invocation.Args.ShouldBe(["-C", p.RepoRoot, "worktree", "add", "-b", p.Branch(Id), p.Worktree(Id)]);
        var stored = await p.Stored(Id);
        stored.State.Value.ShouldBe("backlog");
        stored.Lease!.Owner.Value.ShouldBe("d1");
    }

    [Fact]
    public async Task Submitting_runs_lint_then_tests_in_the_worktree_before_the_commit()
    {
        await using var p = Seeded();
        await p.Claim("dev", "d1");
        p.Runner.Calls.Clear();

        await Pipeline.Ok(p.Submit("dev", "d1", Id, "submitted"));

        p.Runner.Names.ShouldBe(["lint", "run-tests"]);
        p.Runner.Call("lint").Invocation.WorkingDirectory.ShouldBe(p.Worktree(Id));
        p.Runner.Call("run-tests").Invocation.Args.ShouldBe(["test", "--nologo"]);
        p.Runner.Calls.ShouldAllBe(c => c.State == "backlog");
        var stored = await p.Stored(Id);
        stored.State.Value.ShouldBe("in-review");
        stored.Activities.ShouldContain(a => a.Kind.Value == "test-run");
    }

    [Fact]
    public async Task Approval_merges_the_item_branch_before_the_commit_and_removes_the_worktree_after()
    {
        await using var p = Seeded();
        await p.Claim("dev", "d1");
        await Pipeline.Ok(p.Submit("dev", "d1", Id, "submitted"));
        p.Runner.Calls.Clear();

        await p.Claim("reviewer", "r1");
        p.Runner.Calls.ShouldBeEmpty();
        await Pipeline.Ok(p.Submit("reviewer", "r1", Id, "approved"));

        p.Runner.Names.ShouldBe(["merge-branch", "remove-worktree"]);
        p.Runner.Call("merge-branch").Invocation.Args.TakeLast(3).ShouldBe(["--no-ff", "--no-edit", p.Branch(Id)]);
        p.Runner.Call("merge-branch").State.ShouldBe("in-review");
        p.Runner.Call("remove-worktree").State.ShouldBe("done");
        (await p.Stored(Id)).State.Value.ShouldBe("done");
    }

    [Fact]
    public async Task The_whole_flow_runs_its_commands_in_order()
    {
        await using var p = Seeded();

        await p.Claim("dev", "d1");
        await Pipeline.Ok(p.Submit("dev", "d1", Id, "submitted"));
        await p.Claim("reviewer", "r1");
        await Pipeline.Ok(p.Submit("reviewer", "r1", Id, "approved"));

        p.Runner.Names.ShouldBe(["open-worktree", "lint", "run-tests", "merge-branch", "remove-worktree"]);
    }

    [Theory]
    [InlineData("lint", new string[0])]
    [InlineData("run-tests", new[] { "lint" })]
    public async Task A_failing_before_command_rejects_the_submit_and_writes_nothing(string failing, string[] ranBefore)
    {
        await using var p = Seeded();
        await p.Claim("dev", "d1");
        p.Runner.Calls.Clear();
        p.Runner.Exit(failing, 1);
        var before = p.Vault.Markdown(Id);

        (await p.Errors(p.Submit("dev", "d1", Id, "submitted"))).ShouldContain("command-failed");

        p.Runner.Names.ShouldBe([.. ranBefore, failing]);
        (await p.Stored(Id)).State.Value.ShouldBe("backlog");
        p.Vault.Markdown(Id).ShouldBe(before);
    }

    [Fact]
    public async Task A_failing_merge_leaves_the_item_in_review()
    {
        await using var p = Seeded("in-review");
        await p.Claim("reviewer", "r1");
        p.Runner.Exit("merge-branch", 1);

        (await p.Errors(p.Submit("reviewer", "r1", Id, "approved"))).ShouldContain("command-failed");

        p.Runner.Names.ShouldBe(["merge-branch"]);
        (await p.Stored(Id)).State.Value.ShouldBe("in-review");
    }

    [Fact]
    public async Task A_failing_after_command_is_reported_but_the_transition_stays_committed()
    {
        await using var p = Seeded("in-review");
        await p.Claim("reviewer", "r1");
        p.Runner.Exit("remove-worktree", 1);

        var result = await Pipeline.Ok(p.Submit("reviewer", "r1", Id, "approved"));

        (await p.Stored(Id)).State.Value.ShouldBe("done");
        var unfired = result.GetProperty("unfired").EnumerateArray().ShouldHaveSingleItem();
        unfired.GetProperty("code").GetString().ShouldBe("command-failed");
        unfired.GetProperty("target").GetString().ShouldBe("remove-worktree");
    }
}

// Feature sample 11 (a pull request opened before the commit) through the same harness.
public sealed class PullRequestSampleFlowTests
{
    private const string Id = "AW-T-1";
    private const string Title = "Add-login-page";

    private static readonly string[] BeforeCommit = ["lint", "run-tests", "push-branch", "open-pr"];

    private static CommandPipeline Seeded(string status = "backlog")
    {
        var p = CommandPipeline.ForFeature("11-pull-request").Watch(Id);
        p.Vault.Add(Id, Notes.Typed("task", status));
        return p;
    }

    private static Dictionary<string, object?> Output(string title) => new() { ["title"] = title };

    [Fact]
    public async Task Claim_opens_the_worktree()
    {
        await using var p = Seeded();

        await p.Claim("dev", "d1");

        p.Runner.Names.ShouldBe(["open-worktree"]);
    }

    [Fact]
    public async Task Submitting_pushes_the_branch_and_opens_the_pull_request_before_the_commit()
    {
        await using var p = Seeded();
        await p.Claim("dev", "d1");
        p.Runner.Calls.Clear();

        await Pipeline.Ok(p.Submit("dev", "d1", Id, "submitted", Output(Title)));

        p.Runner.Names.ShouldBe(BeforeCommit);
        p.Runner.Calls.ShouldAllBe(c => c.State == "backlog");
        p.Runner.Call("push-branch").Invocation.Args.ShouldBe(["-C", p.RepoRoot, "push", "--set-upstream", "origin", p.Branch(Id)]);
        var pr = p.Runner.Call("open-pr").Invocation;
        pr.Args.ShouldBe(["pr", "create", "--head", p.Branch(Id), "--title", Title, "--body", Id]);
        pr.WorkingDirectory.ShouldBe(p.RepoRoot);
        (await p.Stored(Id)).State.Value.ShouldBe("in-review");
        // The title only feeds the command; it is not written to the note as a section.
        p.Vault.Markdown(Id)!.ShouldNotContain("## Title");
    }

    [Fact]
    public async Task Human_approval_removes_the_worktree_after_the_commit()
    {
        await using var p = Seeded("in-review");

        await Pipeline.Ok(p.Submit("human", "jo", Id, "approved"));

        var call = p.Runner.Calls.ShouldHaveSingleItem();
        call.Name.ShouldBe("remove-worktree");
        call.State.ShouldBe("done");
    }

    [Fact]
    public async Task Human_changes_requested_returns_the_task_to_backlog_without_running_commands()
    {
        await using var p = Seeded("in-review");

        await Pipeline.Ok(p.Submit("human", "jo", Id, "changes-requested"));

        (await p.Stored(Id)).State.Value.ShouldBe("backlog");
        p.Runner.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("-bad")]
    [InlineData("bad;title")]
    [InlineData("Add login page")]
    [InlineData("a b")]
    [InlineData("")]
    public async Task A_title_the_schema_rejects_runs_no_command(string title)
    {
        await using var p = Seeded();
        await p.Claim("dev", "d1");
        p.Runner.Calls.Clear();
        var before = p.Vault.Markdown(Id);

        var result = await p.Submit("dev", "d1", Id, "submitted", Output(title));

        (await Pipeline.Errors(Task.FromResult(result))).ShouldContain("schema-invalid");
        Pointers(result).ShouldAllBe(p => p!.EndsWith("title", StringComparison.Ordinal));
        p.Runner.Calls.ShouldBeEmpty();
        p.Vault.Markdown(Id).ShouldBe(before);
    }

    [Fact]
    public async Task A_missing_title_runs_no_command()
    {
        await using var p = Seeded();
        await p.Claim("dev", "d1");
        p.Runner.Calls.Clear();

        var result = await p.Submit("dev", "d1", Id, "submitted");

        (await Pipeline.Errors(Task.FromResult(result))).ShouldContain("schema-invalid");
        p.Runner.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_title_with_a_space_is_rejected_at_the_title_only()
    {
        await using var p = Seeded();
        await p.Claim("dev", "d1");
        p.Runner.Calls.Clear();

        var result = await p.Submit("dev", "d1", Id, "submitted", Output("Add login page"));

        (await Pipeline.Errors(Task.FromResult(result))).ShouldContain("schema-invalid");
        Pointers(result).ShouldBe(["/title"]);
    }

    [Fact]
    public async Task The_catalog_patterns_take_single_token_titles_and_messages_only()
    {
        await using var p = Seeded();
        var openPr = p.Catalog.Find("open-pr")!.Inputs["title"].Pattern;
        var message = p.Catalog.Find("merge-branch")!.Inputs["message"].Pattern;

        Matches("Add-login-page", openPr).ShouldBeTrue();
        Matches("Add login page", openPr).ShouldBeFalse();
        Matches("Merge-feature-x", message).ShouldBeTrue();
        Matches("Merge feature x", message).ShouldBeFalse();
    }

    [Fact]
    public async Task The_schema_and_the_catalog_allow_the_same_titles()
    {
        await using var p = Seeded();
        var schema = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(Infrastructure.Workflows.WorkflowYaml.SampleDir, "features", "schemas", "pr-submit.json"), TestContext.Current.CancellationToken));
        var fromSchema = schema.RootElement.GetProperty("properties").GetProperty("title").GetProperty("pattern").GetString()!;

        var fromCatalog = p.Catalog.Find("open-pr")!.Inputs["title"].Pattern;

        fromSchema.ShouldBe($"^{fromCatalog}$");
    }

    [Theory]
    [InlineData("lint", 0)]
    [InlineData("run-tests", 1)]
    [InlineData("push-branch", 2)]
    [InlineData("open-pr", 3)]
    public async Task A_failing_before_command_stops_the_list_and_writes_nothing(string failing, int index)
    {
        await using var p = Seeded();
        await p.Claim("dev", "d1");
        p.Runner.Calls.Clear();
        p.Runner.Exit(failing, 1);
        var before = p.Vault.Markdown(Id);

        (await p.Errors(p.Submit("dev", "d1", Id, "submitted", Output(Title)))).ShouldContain("command-failed");

        p.Runner.Names.ShouldBe(BeforeCommit.Take(index + 1));
        (await p.Stored(Id)).State.Value.ShouldBe("backlog");
        p.Vault.Markdown(Id).ShouldBe(before);
    }

    private static bool Matches(string value, string pattern) => System.Text.RegularExpressions.Regex.IsMatch(value, $"^(?:{pattern})$");

    private static IEnumerable<string?> Pointers(ModelContextProtocol.Protocol.CallToolResult result) =>
        Mcp.Reading.TestServer.Json(result).GetProperty("violations").EnumerateArray()
            .Where(v => v.GetProperty("code").GetString() == "schema-invalid").Select(v => v.GetProperty("target").GetString());
}
