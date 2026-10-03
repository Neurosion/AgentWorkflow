using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;
using Shouldly;

namespace AgentWorkflow.Tests.Integration;

// The feature samples run through the real server, so the cookbook's claims are exercised, not just loaded.
public sealed class FeatureSampleFlowTests
{
    private static Pipeline For(string sample) => new(Path.Combine(SampleDir, "features", $"{sample}.workflow.yaml"));

    [Fact]
    public async Task Minimal_claim_then_finish_reaches_done()
    {
        await using var p = For("01-minimal");
        p.Vault.Add("AW-ST-1", Notes.Typed("story", "open"));
        await using var dev = await p.Session("dev", "d1");

        await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }));
        await Pipeline.Ok(dev.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-ST-1", ["trigger"] = "finish", ["output"] = new Dictionary<string, object?>() }));

        (await p.Stored("AW-ST-1")).State.Value.ShouldBe("done");
    }

    [Fact]
    public async Task A_story_advances_to_done_when_its_last_task_finishes()
    {
        await using var p = For("05-children-and-rollups");
        p.Vault.Add("AW-ST-1", Notes.Typed("story", "backlog"));
        await using var architect = await p.Session("architect", "a1");
        await Pipeline.Ok(architect.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "architect" }));
        await Pipeline.Ok(architect.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = "AW-ST-1",
            ["trigger"] = "planned",
            ["output"] = new Dictionary<string, object?> { ["children"] = new Dictionary<string, object?> { ["task"] = new[] { new { title = "Only task" } } } },
        }));
        await Pipeline.Ok(architect.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-ST-1", ["trigger"] = "started", ["output"] = new Dictionary<string, object?>() }));
        (await p.Stored("AW-ST-1")).State.Value.ShouldBe("in-progress");

        await using var dev = await p.Session("dev", "d1");
        var task = (await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }))).GetProperty("item").GetString()!;
        await Pipeline.Ok(dev.CallAsync(ToolNames.Submit, new() { ["item"] = task, ["trigger"] = "finish", ["output"] = new Dictionary<string, object?>() }));

        (await p.Stored(task)).State.Value.ShouldBe("done");
        (await p.Stored("AW-ST-1")).State.Value.ShouldBe("done");
    }

    [Fact]
    public async Task A_lease_that_moves_the_item_returns_it_to_backlog_when_it_lapses()
    {
        await using var p = For("08-leases");
        p.Vault.Add("AW-ST-1", Notes.Typed("story", "building", "lease:\n  owner: d1\n  expires: 2020-01-01T00:00:00Z"));
        await using var other = await p.Session("dev", "d2");

        var claimed = await Pipeline.Ok(other.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }));

        claimed.GetProperty("item").GetString().ShouldBe("AW-ST-1");
        (await p.Stored("AW-ST-1")).Lease!.Owner.Value.ShouldBe("d2");
    }

    [Fact]
    public async Task A_story_without_a_description_cannot_be_built()
    {
        await using var p = For("04-guards-and-output");
        p.Vault.Add("AW-ST-1", Notes.Typed("story", "defined", "lease:\n  owner: d1\n  expires: 2099-01-01T00:00:00Z", "## Acceptance Criteria\nx\n"));
        await using var dev = await p.Session("dev", "d1");

        (await Pipeline.Errors(dev.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-ST-1", ["trigger"] = "built", ["output"] = new Dictionary<string, object?>() })))
            .ShouldContain("guard-failed");
        (await p.Stored("AW-ST-1")).State.Value.ShouldBe("defined");
    }

    [Fact]
    public async Task Cancelling_a_story_obsoletes_its_open_tasks()
    {
        await using var p = For("06-effects");
        p.Vault.Add("AW-ST-1", Notes.Typed("story", "in-progress"));
        p.Vault.Add("AW-T-1", Notes.Typed("task", "backlog", "parent: \"[[AW-ST-1]]\""));
        p.Vault.Add("AW-T-2", Notes.Typed("task", "done", "parent: \"[[AW-ST-1]]\""));
        await using var human = await p.Session("human", "jo");

        await Pipeline.Ok(human.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-ST-1", ["trigger"] = "cancelled", ["output"] = new Dictionary<string, object?>() }));

        (await p.Stored("AW-ST-1")).State.Value.ShouldBe("cancelled");
        (await p.Stored("AW-T-1")).State.Value.ShouldBe("obsolete");
        (await p.Stored("AW-T-2")).State.Value.ShouldBe("done");
    }

    [Fact]
    public async Task An_answered_decision_resumes_the_asking_story()
    {
        await using var p = For("09-ask-and-answer");
        p.Vault.Add("AW-ST-1", Notes.Typed("story", "backlog"));
        await using (var dev = await p.Session("dev", "d1"))
        {
            await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }));
            await Pipeline.Ok(dev.CallAsync(ToolNames.Submit, new()
            {
                ["item"] = "AW-ST-1",
                ["trigger"] = "ask",
                ["output"] = new Dictionary<string, object?> { ["children"] = new Dictionary<string, object?> { ["decision"] = new[] { new { title = "Which one?" } } } },
            }));
        }

        (await p.Stored("AW-ST-1")).State.Value.ShouldBe("awaiting-decision");
        await using var human = await p.Session("human", "jo");
        var open = await Pipeline.Ok(human.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string?> { ["type"] = "decision", ["status"] = "open" } }));
        var decision = open.GetProperty("items").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString()!;
        await Pipeline.Ok(human.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = decision,
            ["trigger"] = "answer",
            ["output"] = new Dictionary<string, object?> { ["answer"] = "The first." },
        }));

        (await p.Stored("AW-ST-1")).State.Value.ShouldBe("backlog");
    }

    private const string Held = "lease:\n  owner: {0}\n  expires: 2099-01-01T00:00:00Z";

    // Three entries into in-review with two bounces between: the history must stay contiguous.
    private static string ThirdReview =>
        "transitions:\n" + string.Concat(Enumerable.Range(0, 5).Select(i =>
            i % 2 == 0
                ? "  - {from: backlog, to: in-review, role: dev, actor: d1, at: 2030-01-01T00:00:00Z}\n"
                : "  - {from: in-review, to: backlog, role: reviewer, actor: r1, at: 2030-01-01T00:00:00Z}\n"));

    [Fact]
    public async Task The_third_review_must_escalate_instead_of_bouncing()
    {
        await using var p = For("12-bounce-cap");
        p.Vault.Add("AW-T-1", Notes.Typed("task", "in-review", string.Format(Held, "r1") + "\n" + ThirdReview));
        await using var reviewer = await p.Session("reviewer", "r1");
        var none = new Dictionary<string, object?>();

        (await Pipeline.Errors(reviewer.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-T-1", ["trigger"] = "changes-requested", ["output"] = none })))
            .ShouldContain("guard-failed");
        await Pipeline.Ok(reviewer.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-T-1", ["trigger"] = "escalated", ["output"] = none }));

        (await p.Stored("AW-T-1")).State.Value.ShouldBe("needs-human");
    }

    [Fact]
    public async Task Custom_fields_are_set_by_effects_cleared_on_the_item_and_queryable()
    {
        await using var p = For("13-custom-fields");
        p.Vault.Add("AW-ST-1", Notes.Typed("story", "backlog"));
        p.Vault.Add("AW-ST-1-T-1", Notes.Typed("task", "backlog", "parent: \"[[AW-ST-1]]\"\nurgent: true\nestimate: 3"));
        p.Vault.Add("AW-ST-1-T-2", Notes.Typed("task", "backlog", "parent: \"[[AW-ST-1]]\""));
        await using var dev = await p.Session("dev", "d1");
        var none = new Dictionary<string, object?>();

        await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }));
        await Pipeline.Ok(dev.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-ST-1", ["trigger"] = "started", ["output"] = none }));

        var kept = await p.Stored("AW-ST-1-T-1");
        var defaulted = await p.Stored("AW-ST-1-T-2");
        kept.Fields["estimate"].Text.ShouldBe("3");
        defaulted.Fields["estimate"].Text.ShouldBe("1");
        defaulted.Fields["team"].Text.ShouldBe("platform");
        var platform = await Pipeline.Ok(dev.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string?> { ["team"] = "platform" } }));
        platform.GetProperty("items").GetArrayLength().ShouldBe(2);

        var claimed = (await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }))).GetProperty("item").GetString()!;
        await Pipeline.Ok(dev.CallAsync(ToolNames.Submit, new() { ["item"] = claimed, ["trigger"] = "finish", ["output"] = none }));
        (await p.Stored(claimed)).Fields["urgent"].Text.ShouldBe("false");
    }

    [Fact]
    public async Task Any_role_can_obsolete_a_story_and_a_dev_claim_still_finishes_one()
    {
        await using var p = For("02-roles");
        p.Vault.Add("AW-ST-1", Notes.Typed("story", "open"));
        p.Vault.Add("AW-ST-2", Notes.Typed("story", "open"));
        await using var human = await p.Session("human", "jo");
        await using var dev = await p.Session("dev", "d1");
        var none = new Dictionary<string, object?>();

        // `everyone` includes claimers, so obsoleting needs the lease: only the holder may.
        var claimed = (await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }))).GetProperty("item").GetString()!;
        (await Pipeline.Errors(human.CallAsync(ToolNames.Submit, new() { ["item"] = claimed, ["trigger"] = "obsoleted", ["output"] = none })))
            .ShouldContain("lease-held");
        await Pipeline.Ok(dev.CallAsync(ToolNames.Submit, new() { ["item"] = claimed, ["trigger"] = "obsoleted", ["output"] = none }));
        var next = (await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }))).GetProperty("item").GetString()!;
        await Pipeline.Ok(dev.CallAsync(ToolNames.Submit, new() { ["item"] = next, ["trigger"] = "finish", ["output"] = none }));

        (await p.Stored(claimed)).State.Value.ShouldBe("obsolete");
        (await p.Stored(next)).State.Value.ShouldBe("done");
    }

    [Fact]
    public async Task A_template_alias_and_its_role_override_both_work()
    {
        await using var p = For("03-templates");
        p.Vault.Add("AW-ST-1", Notes.Typed("story", "open"));
        p.Vault.Add("AW-ST-2", Notes.Typed("story", "open"));
        await using var human = await p.Session("human", "jo");
        await using var dev = await p.Session("dev", "d1");
        var none = new Dictionary<string, object?>();

        await Pipeline.Ok(human.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-ST-1", ["trigger"] = "dropped", ["output"] = none }));
        await Pipeline.Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }));
        (await Pipeline.Errors(dev.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-ST-2", ["trigger"] = "dropped", ["output"] = none })))
            .ShouldNotBeEmpty();
        await Pipeline.Ok(dev.CallAsync(ToolNames.Submit, new() { ["item"] = "AW-ST-2", ["trigger"] = "abandoned", ["output"] = none }));

        (await p.Stored("AW-ST-1")).State.Value.ShouldBe("obsolete");
        (await p.Stored("AW-ST-2")).State.Value.ShouldBe("obsolete");
    }

    [Fact]
    public async Task Review_findings_are_filed_as_child_items_and_block_approval()
    {
        await using var p = For("07-review-and-findings");
        p.Vault.Add("AW-T-1", Notes.Typed("task", "in-review", string.Format(Held, "r1")));
        await using var reviewer = await p.Session("reviewer", "r1");

        await Pipeline.Ok(reviewer.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = "AW-T-1",
            ["trigger"] = "changes-requested",
            ["output"] = new Dictionary<string, object?> { ["outcome"] = "findings", ["findings"] = new[] { new { title = "Null check" } } },
        }));

        var open = await Pipeline.Ok(reviewer.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string?> { ["type"] = "finding", ["status"] = "open" } }));
        open.GetProperty("items").GetArrayLength().ShouldBe(1);
        (await p.Stored("AW-T-1")).State.Value.ShouldBe("in-review");

        await Pipeline.Ok(reviewer.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "reviewer" }));
        (await Pipeline.Errors(reviewer.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = "AW-T-1",
            ["trigger"] = "approved",
            ["output"] = new Dictionary<string, object?> { ["outcome"] = "clean", ["findings"] = Array.Empty<object>() },
        }))).ShouldNotBeEmpty();
    }
}
