using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;
using Shouldly;

namespace AgentWorkflow.Tests.Integration;

// kanban.reviewed: a spec review bounces the story back to its producer, who must be able to read why.
public sealed class ReviewedFlowTests : IAsyncDisposable
{
    private const string Story = "AW-US-1";
    private const string FindingText = "Failure path has no acceptance criterion.";

    private readonly CommandPipeline _p = new(Path.Combine(SampleDir, "kanban.reviewed.workflow.yaml"));

    private static Dictionary<string, object?> Definition => new()
    {
        ["description"] = "Agents share one workflow.",
        ["use-cases"] = "Claim, submit, review.",
        ["acceptance-criteria"] = "The story reaches done.",
    };

    public ValueTask DisposeAsync() => _p.DisposeAsync();

    [Fact]
    public async Task Definition_review_approves_forward_and_findings_bounce_to_the_business_analyst_with_readable_findings()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "backlog"));
        await _p.ClaimAndSubmit("business-analyst", "ba-1", Definition);
        (await _p.Stored(Story)).State.Value.ShouldBe("definition-review");

        await _p.ClaimAndSubmit("spec-reviewer", "rev-1", new()
        {
            ["outcome"] = "findings",
            ["findings"] = new[] { new { title = "Missing failure AC", text = FindingText } },
        });
        (await _p.Stored(Story)).State.Value.ShouldBe("backlog");

        await using var ba = await _p.Session("business-analyst", "ba-1");
        var context = await Pipeline.Ok(ba.CallAsync(ToolNames.GetContext, new() { ["item"] = Story, ["stage"] = "backlog" }));
        var feedback = context.GetProperty("feedback").EnumerateArray().ShouldHaveSingleItem();
        feedback.GetProperty("by").GetString().ShouldBe("rev-1");
        var finding = feedback.GetProperty("findings").EnumerateArray().ShouldHaveSingleItem();
        finding.GetProperty("title").GetString().ShouldBe("Missing failure AC");
        finding.GetProperty("text").GetString().ShouldBe(FindingText);

        // The producer's resubmit resolves the feedback, so the next stage starts clean.
        await _p.ClaimAndSubmit("business-analyst", "ba-1", Definition);
        await using var rev = await _p.Session("spec-reviewer", "rev-1");
        (await Pipeline.Ok(rev.CallAsync(ToolNames.GetContext, new() { ["item"] = Story, ["stage"] = "definition-review" })))
            .GetProperty("feedback").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Spike_is_answered_reviewed_and_done_without_any_merge()
    {
        const string Spike = "AW-SP-1";
        _p.Vault.Add(Spike, Notes.Typed("spike", "backlog", body: "## Description\nWhich queue fits?\n"));

        await _p.ClaimAndSubmit("architect", "arch-1", new() { ["answer"] = "Use the outbox pattern." });
        (await _p.Stored(Spike)).State.Value.ShouldBe("in-review");

        await _p.ClaimAndSubmit("spec-reviewer", "rev-1", new()
        {
            ["outcome"] = "findings",
            ["findings"] = new[] { new { title = "No trade-offs", text = "Compare with polling." } },
        });
        (await _p.Stored(Spike)).State.Value.ShouldBe("backlog");

        await _p.ClaimAndSubmit("architect", "arch-1", new() { ["answer"] = "Outbox beats polling on latency and ordering." });
        await _p.ClaimAndSubmit("spec-reviewer", "rev-1", Clean);

        (await _p.Stored(Spike)).State.Value.ShouldBe("done");
    }

    private static Dictionary<string, object?> Design(string direction, string? taskId = null) => new()
    {
        ["technical-direction"] = direction,
        ["children"] = new Dictionary<string, object?>
        {
            ["task"] = new[] { Task(taskId) },
            ["code-review"] = new[] { new { title = "Code review" } },
            ["security-review"] = new[] { new { title = "Security review" } },
        },
    };

    private static Dictionary<string, object?> Task(string? id)
    {
        var task = new Dictionary<string, object?> { ["title"] = "Build it", ["scope"] = new[] { "src/A/**" } };
        if (id is not null)
        {
            task["id"] = id;
        }

        return task;
    }

    private static Dictionary<string, object?> Clean => new() { ["outcome"] = "clean", ["findings"] = Array.Empty<object>() };

    [Fact]
    public async Task Story_passes_three_reviews_with_a_design_bounce_and_reaches_test_planned()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "backlog"));
        await _p.ClaimAndSubmit("business-analyst", "ba-1", Definition);
        await _p.ClaimAndSubmit("spec-reviewer", "rev-1", Clean);
        (await _p.Stored(Story)).State.Value.ShouldBe("defined");

        await _p.ClaimAndSubmit("architect", "arch-1", Design("Draft."));
        (await _p.Stored(Story)).State.Value.ShouldBe("design-review");
        await _p.ClaimAndSubmit("spec-reviewer", "rev-1", new()
        {
            ["outcome"] = "findings",
            ["findings"] = new[] { new { title = "Task too broad", text = "Split the build task." } },
        });
        (await _p.Stored(Story)).State.Value.ShouldBe("defined");

        await using (var arch = await _p.Session("architect", "arch-1"))
        {
            (await Pipeline.Ok(arch.CallAsync(ToolNames.GetContext, new() { ["item"] = Story, ["stage"] = "defined" })))
                .GetProperty("feedback").EnumerateArray().ShouldHaveSingleItem();
        }

        // The bounce swept the first set to obsolete, so the resubmit creates a fresh set; a swept child cannot be revised by id.
        await _p.ClaimAndSubmit("architect", "arch-1", Design("Revised."));
        await _p.ClaimAndSubmit("spec-reviewer", "rev-1", Clean);
        (await _p.Stored(Story)).State.Value.ShouldBe("architected");
        (await _p.Stored("AW-US-1-T1")).State.Value.ShouldBe("obsolete");

        await _p.ClaimAndSubmit("qa", "qa-1", new() { ["test-plan"] = "TP-1 flow." });
        (await _p.Stored(Story)).State.Value.ShouldBe("plan-review");
        await _p.ClaimAndSubmit("spec-reviewer", "rev-1", Clean);

        (await _p.History(Story)).Select(t => t.To).ShouldBe(
            ["definition-review", "defined", "design-review", "defined", "design-review", "architected", "plan-review", "test-planned"]);
    }
}
