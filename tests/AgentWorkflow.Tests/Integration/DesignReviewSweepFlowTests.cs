using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Integration;

// kanban.reviewed: a design-review bounce obsoletes the stale child set so the architect's resubmit starts clean.
public sealed class DesignReviewSweepFlowTests : IAsyncDisposable
{
    private const string Story = "AW-US-1";
    private const string Held = "lease:\n  owner: d1\n  expires: 2099-01-01T00:00:00Z";

    private static Dictionary<string, object?> Findings => new()
    {
        ["outcome"] = "findings",
        ["findings"] = new[] { new { title = "Wrong split", text = "Re-cut the tasks." } },
    };

    private static Dictionary<string, object?> Children => new()
    {
        ["technical-direction"] = "Re-cut.",
        ["children"] = new Dictionary<string, object?>
        {
            ["task"] = new[] { new { title = "Build it again" } },
            ["code-review"] = new[] { new { title = "Code review" } },
            ["security-review"] = new[] { new { title = "Security review" } },
        },
    };

    private readonly CommandPipeline _p = new(Path.Combine(SampleDir, "kanban.reviewed.workflow.yaml"));

    public ValueTask DisposeAsync() => _p.DisposeAsync();

    private void Add(string id, string type, string state, string parent = Story, string extra = "") =>
        _p.Vault.Add(id, Notes.Typed(type, state, $"parent: \"[[{parent}]]\"\n{extra}"));

    private async Task State(string id, string expected) => (await _p.Stored(id)).State.Value.ShouldBe(expected, id);

    private async Task Bounce(string story = Story)
    {
        var item = (await _p.Claim("spec-reviewer", "rev-1")).GetProperty("item").GetString()!;
        item.ShouldBe(story);
        await Pipeline.Ok(_p.Submit("spec-reviewer", "rev-1", item, "changes-requested", Findings));
    }

    private void SeedStaleSet()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "design-review", body: "## Description" + Environment.NewLine + "x" + Environment.NewLine));
        Add("AW-T-1", "task", "backlog");
        Add("AW-T-2", "task", "in-review");
        Add("AW-CR-1", "code-review", "pending");
        Add("AW-SR-1", "security-review", "pending");
    }

    [Fact]
    public async Task A_design_review_bounce_obsoletes_the_non_terminal_tasks_and_reviews()
    {
        SeedStaleSet();

        await Bounce();

        await State(Story, "defined");
        foreach (var id in new[] { "AW-T-1", "AW-T-2", "AW-CR-1", "AW-SR-1" })
        {
            await State(id, "obsolete");
        }
    }

    [Fact]
    public async Task The_sweep_ends_the_open_work_under_the_swept_children_too()
    {
        SeedStaleSet();
        Add("AW-R-1", "finding", "open", "AW-T-1");
        Add("AW-D-1", "decision", "open", "AW-R-1");

        await Bounce();

        await State("AW-R-1", "wont-fix");
        await State("AW-D-1", "obsolete");
    }

    [Fact]
    public async Task A_swept_child_loses_another_agents_lease_and_the_holder_is_refused()
    {
        SeedStaleSet();
        Add("AW-T-3", "task", "backlog", extra: Held);

        await Bounce();

        var stored = await _p.Stored("AW-T-3");
        stored.State.Value.ShouldBe("obsolete");
        stored.Lease.ShouldBeNull();
        (await _p.Errors(_p.Submit("dev", "d1", "AW-T-3", "submitted", new() { ["commit"] = "abc" }))).ShouldBe(["illegal-transition"]);
    }

    [Fact]
    public async Task Done_children_and_story_level_records_are_left_alone()
    {
        SeedStaleSet();
        Add("AW-T-3", "task", "done");
        Add("AW-CR-2", "code-review", "passed");
        Add("AW-F-1", "flag", "open");
        var done = _p.Vault.Markdown("AW-T-3");

        await Bounce();

        await State("AW-T-3", "done");
        await State("AW-CR-2", "passed");
        await State("AW-F-1", "open");
        _p.Vault.Markdown("AW-T-3").ShouldBe(done);
    }

    [Fact]
    public async Task The_architect_resubmit_after_a_bounce_leaves_a_clean_live_set_and_the_story_can_reach_test_planned()
    {
        SeedStaleSet();
        await Bounce();

        var item = (await _p.Claim("architect", "arch-1")).GetProperty("item").GetString()!;
        var result = await Pipeline.Ok(_p.Submit("architect", "arch-1", item, "drafted", Children));
        await State(Story, "design-review");

        foreach (var id in new[] { "AW-T-1", "AW-T-2", "AW-CR-1", "AW-SR-1" })
        {
            await State(id, "obsolete");
        }

        var created = result.GetProperty("created").EnumerateArray().Select(c => c.ValueKind == System.Text.Json.JsonValueKind.String ? c.GetString()! : c.GetProperty("id").GetString()!).ToList();
        created.Count.ShouldBe(3);
        foreach (var id in created)
        {
            (await _p.Stored(id)).State.Value.ShouldBeOneOf("backlog", "pending");
        }

        await Approve();
        await _p.ClaimAndSubmit("qa", "qa-1", new() { ["test-plan"] = "TP-1." });
        await Approve();

        await State(Story, "test-planned");
    }

    private async Task Approve()
    {
        var item = (await _p.Claim("spec-reviewer", "rev-1")).GetProperty("item").GetString()!;
        await Pipeline.Ok(_p.Submit("spec-reviewer", "rev-1", item, "approved", new() { ["outcome"] = "clean", ["findings"] = Array.Empty<object>() }));
    }

    [Fact]
    public async Task A_plan_review_bounce_does_not_sweep_the_tasks()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "plan-review"));
        Add("AW-T-1", "task", "backlog");
        Add("AW-CR-1", "code-review", "pending");
        Add("AW-SR-1", "security-review", "pending");

        await Bounce();

        await State(Story, "architected");
        await State("AW-T-1", "backlog");
        await State("AW-CR-1", "pending");
        await State("AW-SR-1", "pending");
    }

    // Consequence of the sweep: a swept child is terminal, so the architect cannot revise it in place by id.
    [Fact]
    public async Task The_architect_cannot_revise_a_swept_child_by_id()
    {
        SeedStaleSet();
        await Bounce();
        var revise = Children;
        ((Dictionary<string, object?>)revise["children"]!)["task"] = new[] { new { id = "AW-T-1", title = "Revised" } };
        var item = (await _p.Claim("architect", "arch-1")).GetProperty("item").GetString()!;

        (await _p.Errors(_p.Submit("architect", "arch-1", item, "drafted", revise))).ShouldContain("rejected");

        await State(Story, "defined");
    }
}
