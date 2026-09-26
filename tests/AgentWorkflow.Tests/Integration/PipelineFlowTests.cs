using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Cli;
using Shouldly;

namespace AgentWorkflow.Tests.Integration;

// Sample kanban end to end: each role is its own MCP session against one fake vault.
public sealed class PipelineFlowTests : IDisposable
{
    private const string Story = "AW-US-1";
    private const string Task1 = "AW-US-1-T1";
    private const string CodeReview = "AW-US-1-CR1";
    private const string SecurityReview = "AW-US-1-SR1";

    private readonly Pipeline _p = new();
    private readonly TempRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    private static Dictionary<string, object?> Clean => new() { ["outcome"] = "clean", ["findings"] = Array.Empty<object>() };

    private static Dictionary<string, object?> Findings(params object[] findings) => new() { ["outcome"] = "findings", ["findings"] = findings };

    // Story backlog → architected with its tasks and review children → test-planned → in-progress.
    private async Task PlanStory()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "backlog"));
        await _p.ClaimAndSubmit("business-analyst", "ba-1", new()
        {
            ["description"] = "Agents share one workflow.",
            ["use-cases"] = "Claim, submit, review.",
            ["acceptance-criteria"] = "The story reaches done.",
        });
        await _p.ClaimAndSubmit("architect", "arch-1", new()
        {
            ["technical-direction"] = "One MCP server.",
            ["children"] = new Dictionary<string, object?>
            {
                ["task"] = new[] { new { title = "Build it", scope = new[] { "src/A/**" } } },
                ["code-review"] = new[] { new { title = "Code review" } },
                ["security-review"] = new[] { new { title = "Security review" } },
            },
        });
        await _p.ClaimAndSubmit("qa", "qa-1", new() { ["test-plan"] = "TP-1 flow." });
        await _p.Fire("dev", "dev-1", Story, "started");
    }

    // The only task done by dev and code review: the story rolls up to in-review, reviews pending.
    private async Task BuildTask()
    {
        (await _p.ClaimAndSubmit("dev", "dev-1", [])).ShouldBe(Task1);
        (await _p.ClaimAndSubmit("code-reviewer", "cr-1", Clean)).ShouldBe(Task1);
        (await _p.Stored(Story)).State.Value.ShouldBe("in-review");
    }

    // UC: full story flow.
    [Fact]
    public async Task Story_runs_from_backlog_to_done_through_every_role()
    {
        await PlanStory();
        (await _p.Stored(Task1)).Scope.Globs.ShouldBe(["src/A/**"]);
        (await _p.Stored(CodeReview)).State.Value.ShouldBe("pending");
        (await _p.Stored(SecurityReview)).State.Value.ShouldBe("pending");

        await BuildTask();
        (await _p.ClaimAndSubmit("code-reviewer", "cr-1", Clean)).ShouldBe(CodeReview);
        (await _p.ClaimAndSubmit("security-reviewer", "sr-1", Clean)).ShouldBe(SecurityReview);
        await _p.Fire("human", "james", Story, "approved");

        (await _p.History(Story)).ShouldBe([
            ("defined", "business-analyst"), ("architected", "architect"), ("test-planned", "qa"),
            ("in-progress", "dev"), ("in-review", "rollup"), ("done", "human"),
        ]);
        (await _p.History(Task1)).ShouldBe([("in-review", "dev"), ("done", "code-reviewer")]);
        (await _p.History(CodeReview)).ShouldBe([("passed", "code-reviewer")]);
        (await _p.History(SecurityReview)).ShouldBe([("passed", "security-reviewer")]);
        foreach (var id in new[] { Story, Task1, CodeReview, SecurityReview })
        {
            (await _p.Stored(id)).Lease.ShouldBeNull();
        }
    }

    // UC: review findings become finding children; the fix reopens the review, which then passes.
    [Fact]
    public async Task Review_findings_are_fixed_and_the_review_passes_before_done()
    {
        await PlanStory();
        await BuildTask();
        (await _p.ClaimAndSubmit("code-reviewer", "cr-1", Clean)).ShouldBe(CodeReview);
        (await _p.ClaimAndSubmit("security-reviewer", "sr-1", Findings(new { title = "Unchecked input" }))).ShouldBe(SecurityReview);
        const string finding = "AW-US-1-SR1-R1";
        (await _p.Stored(SecurityReview)).State.Value.ShouldBe("changes-requested");
        (await _p.Stored(finding)).State.Value.ShouldBe("open");

        await using (var human = await _p.Session("human", "james"))
        {
            (await Pipeline.Errors(human.CallAsync(ToolNames.Submit, new() { ["item"] = Story, ["output"] = new Dictionary<string, object?>(), ["trigger"] = "approved" })))
                .ShouldContain("rollup-blocked");
        }

        (await _p.ClaimAndSubmit("dev", "dev-1", [])).ShouldBe(finding);
        (await _p.Stored(finding)).State.Value.ShouldBe("fixed");
        (await _p.History(SecurityReview)).ShouldBe([("changes-requested", "security-reviewer"), ("pending", "rollup")]);

        (await _p.ClaimAndSubmit("security-reviewer", "sr-1", Clean)).ShouldBe(SecurityReview);
        await _p.Fire("human", "james", Story, "approved");

        (await _p.Stored(Story)).State.Value.ShouldBe("done");
    }

    // TP-143, TP-144: ask parks the item; only the human answers, returning it to its pre-ask state.
    [Fact]
    public async Task Decision_parks_the_item_and_the_answer_returns_it()
    {
        await PlanStory();
        await using (var dev = await _p.Session("dev", "dev-1"))
        {
            await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }));
            (await Pipeline.Ok(dev.CallAsync(ToolNames.AskDecision, new() { ["item"] = Task1, ["question"] = "Which store?" })))
                .GetProperty("state").GetString().ShouldBe("awaiting-human");
            (await dev.ToolNamesAsync()).ShouldNotContain(ToolNames.AnswerDecision);
            (await Pipeline.Errors(dev.CallAsync(ToolNames.AnswerDecision, new() { ["item"] = Task1, ["answer"] = "vault" }))).ShouldContain("role-denied");
        }

        (await _p.As("human", "james", ToolNames.AnswerDecision, new() { ["item"] = Task1, ["answer"] = "vault" }))
            .GetProperty("state").GetString().ShouldBe("backlog");

        var task = await _p.Stored(Task1);
        task.Decisions.ShouldHaveSingleItem().Answer.ShouldBe("vault");
        (await _p.History(Task1)).Select(t => t.To).ShouldBe(["awaiting-human", "backlog"]);
        (await _p.Stored(Story)).State.Value.ShouldBe("in-progress");
    }

    [Fact]
    public async Task Wrong_role_is_denied_and_nothing_is_written()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "defined"));
        var before = _p.Vault.Markdown(Story);
        await using var dev = await _p.Session("dev", "dev-1");

        (await Pipeline.Errors(dev.CallAsync(ToolNames.Submit, new() { ["item"] = Story, ["output"] = new Dictionary<string, object?>(), ["trigger"] = "architected" })))
            .ShouldContain("role-denied");
        _p.Vault.Markdown(Story).ShouldBe(before);
    }

    [Fact]
    public async Task Submit_without_a_lease_is_rejected()
    {
        await PlanStory();
        var before = _p.Vault.Markdown(Task1);
        await using var dev = await _p.Session("dev", "dev-1");

        (await Pipeline.Errors(dev.CallAsync(ToolNames.Submit, new() { ["item"] = Task1, ["output"] = new Dictionary<string, object?>() })))
            .ShouldContain("lease-held");
        _p.Vault.Markdown(Task1).ShouldBe(before);
    }

    // TP-140: a concurrent edit lands between the submit's read and its write; the stale write is refused.
    [Fact]
    public async Task Stale_token_writes_nothing()
    {
        await PlanStory();
        await using var dev = await _p.Session("dev", "dev-1");
        await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }));
        var concurrent = _p.Vault.Markdown(Task1)! + "\nEdited by hand.\n";
        _p.Vault.Intercept = r =>
        {
            if (r.Method == HttpMethod.Patch && _p.Vault.Markdown(Task1) != concurrent)
            {
                _p.Vault.Add(Task1, concurrent, "v-hand");
            }

            return null;
        };

        (await Pipeline.Errors(dev.CallAsync(ToolNames.Submit, new() { ["item"] = Task1, ["output"] = new Dictionary<string, object?>() })))
            .ShouldContain("precondition-failed");
        _p.Vault.Markdown(Task1).ShouldBe(concurrent);
    }

    // TP-145: the hook verb resolves the dev's live claim and checks the path against its scope.
    [Fact]
    public async Task Hook_allows_claimed_scope_and_blocks_the_rest()
    {
        await PlanStory();
        (await _p.Hook("dev-1", _repo.Root, "src/A/x.cs")).Code.ShouldBe(2, "no claim yet");

        await _p.As("dev", "dev-1", ToolNames.ClaimNext, new() { ["role"] = "dev" });

        var allowed = await _p.Hook("dev-1", _repo.Root, "src/A/x.cs");
        allowed.Code.ShouldBe(0, allowed.Stderr);
        var outOfScope = await _p.Hook("dev-1", _repo.Root, "docs/x.md");
        (outOfScope.Code, outOfScope.Stderr.Contains("out-of-scope", StringComparison.Ordinal)).ShouldBe((2, true));
        (await _p.Hook("dev-1", _repo.Root, "../outside/secret.cs")).Code.ShouldBe(2);
        (await _p.Hook("dev-2", _repo.Root, "src/A/x.cs")).Code.ShouldBe(2, "another actor holds the claim");
    }
}
