using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Integration;

// kanban.reviewed: one human cancel terminates a story and every open descendant.
public sealed class StoryCancelCascadeFlowTests : IAsyncDisposable
{
    private const string Story = "AW-US-1";
    private const string Held = "lease:\n  owner: d1\n  expires: 2099-01-01T00:00:00Z";

    public static TheoryData<string> AgentRoles() => new()
    {
        "dev", "qa", "architect", "business-analyst", "spec-reviewer", "code-reviewer", "security-reviewer",
    };

    private readonly CommandPipeline _p = new(Path.Combine(SampleDir, "kanban.reviewed.workflow.yaml"));

    public ValueTask DisposeAsync() => _p.DisposeAsync();

    private void Add(string id, string type, string state, string parent = Story, string extra = "") =>
        _p.Vault.Add(id, Notes.Typed(type, state, $"parent: \"[[{parent}]]\"\n{extra}"));

    private Task<System.Text.Json.JsonElement> Cancel() => Pipeline.Ok(_p.Submit("human", "jo", Story, "cancelled"));

    private async Task AllShouldBe(Dictionary<string, string> expected)
    {
        foreach (var (id, state) in expected)
        {
            (await _p.Stored(id)).State.Value.ShouldBe(state, id);
        }
    }

    [Fact]
    public async Task Cancelling_a_story_terminates_every_open_descendant_in_one_action_and_leaves_done_ones()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        Add("AW-T-1", "task", "backlog");
        Add("AW-T-2", "task", "in-review");
        Add("AW-T-3", "task", "done");
        Add("AW-CR-1", "code-review", "pending");
        Add("AW-SR-1", "security-review", "changes-requested");
        Add("AW-R-1", "finding", "open", "AW-T-1");
        Add("AW-R-2", "finding", "awaiting-decision", "AW-CR-1");
        Add("AW-D-1", "decision", "open", "AW-R-2");
        Add("AW-F-1", "flag", "open", "AW-D-1");
        Add("AW-D-2", "decision", "open");
        Add("AW-F-2", "flag", "open");
        var done = _p.Vault.Markdown("AW-T-3");

        await Cancel();

        await AllShouldBe(new()
        {
            [Story] = "cancelled",
            ["AW-T-1"] = "obsolete", ["AW-T-2"] = "obsolete", ["AW-CR-1"] = "obsolete", ["AW-SR-1"] = "obsolete",
            ["AW-R-1"] = "wont-fix", ["AW-R-2"] = "wont-fix",
            ["AW-D-1"] = "obsolete", ["AW-D-2"] = "obsolete",
            ["AW-F-1"] = "superseded", ["AW-F-2"] = "superseded",
            ["AW-T-3"] = "done",
        });
        _p.Vault.Markdown("AW-T-3").ShouldBe(done);
    }

    [Theory]
    [MemberData(nameof(AgentRoles))]
    public async Task An_agent_role_cannot_cancel_a_story_and_is_not_offered_it(string role)
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        Add("AW-T-1", "task", "backlog");
        var story = _p.Vault.Markdown(Story);
        var task = _p.Vault.Markdown("AW-T-1");
        var writes = _p.Vault.Writes.Count();

        await using (var s = await _p.Session(role, $"{role}-1"))
        {
            var permitted = await Pipeline.Ok(s.CallAsync(ToolNames.ListPermittedActions, new() { ["item"] = Story }));
            permitted.GetProperty("triggers").EnumerateArray().Select(t => t.GetString()).ShouldNotContain("cancelled");
        }

        (await _p.Errors(_p.CallAsync(role, $"{role}-1", ToolNames.Submit, new() { ["item"] = Story, ["trigger"] = "cancelled", ["output"] = new Dictionary<string, object?>() })))
            .ShouldContain("role-denied");

        _p.Vault.Writes.Count().ShouldBe(writes);
        _p.Vault.Markdown(Story).ShouldBe(story);
        _p.Vault.Markdown("AW-T-1").ShouldBe(task);
    }

    [Fact]
    public async Task Swept_children_lose_their_leases_and_the_holders_next_write_is_refused()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        Add("AW-T-1", "task", "backlog", extra: Held);
        Add("AW-CR-1", "code-review", "pending", extra: Held);

        await Cancel();

        foreach (var id in new[] { "AW-T-1", "AW-CR-1" })
        {
            var stored = await _p.Stored(id);
            stored.State.Value.ShouldBe("obsolete");
            stored.Lease.ShouldBeNull();
        }

        (await _p.Errors(_p.Submit("dev", "d1", "AW-T-1", "submitted", new() { ["commit"] = "abc" }))).ShouldBe(["illegal-transition"]);
    }

    // No item can be reached by two paths: each has one parent, and every swept state is terminal, which
    // has no actions, so no parent advance can re-fire on an item the sweep already moved. (Verified:
    // removing the planner's already-changed guard leaves this test green.) This pins the nested-parked shape only.
    [Fact]
    public async Task A_decision_under_a_parked_task_ends_terminal_with_no_cascade_error()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        Add("AW-T-1", "task", "awaiting-decision");
        Add("AW-D-1", "decision", "open", "AW-T-1");
        Add("AW-D-2", "decision", "open");

        await Cancel();

        await AllShouldBe(new() { [Story] = "cancelled", ["AW-T-1"] = "obsolete", ["AW-D-1"] = "obsolete", ["AW-D-2"] = "obsolete" });
    }

    // AW-T-9 stays live: with obsolete counting toward tasks-complete (explicit [done, obsolete] selector), a story
    // whose only task is obsoleted would advance to in-review. That advance is intended; this test is about descendants.
    [Fact]
    public async Task A_human_obsoleting_a_task_also_terminates_its_open_descendants()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        Add("AW-T-1", "task", "backlog");
        Add("AW-R-1", "finding", "open", "AW-T-1");
        Add("AW-D-1", "decision", "open", "AW-R-1");
        Add("AW-F-1", "flag", "open", "AW-D-1");
        Add("AW-R-2", "finding", "fixed", "AW-T-1");
        Add("AW-T-9", "task", "backlog");

        await Pipeline.Ok(_p.Submit("human", "jo", "AW-T-1", "obsoleted"));

        await AllShouldBe(new()
        {
            ["AW-T-1"] = "obsolete", ["AW-R-1"] = "wont-fix", ["AW-D-1"] = "obsolete", ["AW-F-1"] = "superseded", ["AW-R-2"] = "fixed", [Story] = "in-progress",
        });
    }

    [Fact]
    public async Task A_story_with_199_descendants_is_cancelled_in_exactly_200_steps()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        for (var i = 1; i <= 199; i++)
        {
            Add($"AW-T-{i}", "task", "backlog");
        }

        var result = await Cancel();

        result.GetProperty("steps").GetArrayLength().ShouldBe(200);
        (await _p.Stored(Story)).State.Value.ShouldBe("cancelled");
        (await _p.Stored("AW-T-199")).State.Value.ShouldBe("obsolete");
    }

    [Fact]
    public async Task A_story_with_200_descendants_is_refused_whole_with_nothing_written()
    {
        _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        for (var i = 1; i <= 200; i++)
        {
            Add($"AW-T-{i}", "task", "backlog");
        }

        var writes = _p.Vault.Writes.Count();

        (await _p.Errors(_p.Submit("human", "jo", Story, "cancelled"))).ShouldContain("cascade-limit");

        _p.Vault.Writes.Count().ShouldBe(writes);
        (await _p.Stored(Story)).State.Value.ShouldBe("in-progress");
        (await _p.Stored("AW-T-1")).State.Value.ShouldBe("backlog");
        (await _p.Stored("AW-T-200")).State.Value.ShouldBe("backlog");
    }
}
