using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Shouldly;
using static AgentWorkflow.Tests.Infrastructure.Workflows.WorkflowYaml;

namespace AgentWorkflow.Tests.Integration;

// kanban.reviewed: only a human can obsolete a task, code-review or security-review, with or without an agent's lease.
public sealed class LeafCancelFlowTests : IAsyncDisposable
{
    private const string Story = "AW-US-1";
    private const string Held = "lease:\n  owner: d1\n  expires: 2099-01-01T00:00:00Z";

    private static readonly (string Type, string[] States)[] Leaves =
    [
        ("task", ["backlog", "in-review", "awaiting-decision"]),
        ("code-review", ["pending", "changes-requested", "awaiting-decision"]),
        ("security-review", ["pending", "changes-requested", "awaiting-decision"]),
    ];

    public static TheoryData<string, string> OpenLeaves
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var (type, states) in Leaves)
            {
                foreach (var state in states)
                {
                    data.Add(type, state);
                }
            }

            return data;
        }
    }

    public static TheoryData<string, string> AgentRoles => Combine(
        ["dev", "qa", "architect", "business-analyst", "spec-reviewer", "code-reviewer", "security-reviewer"], ["task", "code-review", "security-review"]);

    private readonly CommandPipeline _p = new(Path.Combine(SampleDir, "kanban.reviewed.workflow.yaml"));

    public ValueTask DisposeAsync() => _p.DisposeAsync();

    private static TheoryData<string, string> Combine(string[] roles, string[] types)
    {
        var data = new TheoryData<string, string>();
        foreach (var role in roles)
        {
            foreach (var type in types)
            {
                data.Add(role, type);
            }
        }

        return data;
    }

    private static string Initial(string type) => type == "task" ? "backlog" : "pending";

    private string Leaf(string type, string status, string extra = "")
    {
        if (_p.Vault.Markdown(Story) is null)
        {
            _p.Vault.Add(Story, Notes.Typed("story", "in-progress"));
        }

        return Notes.Typed(type, status, $"parent: \"[[{Story}]]\"\n{extra}");
    }

    private async Task<string[]> Permitted(string role, string item)
    {
        await using var s = await _p.Session(role, $"{role}-1");
        var result = await Pipeline.Ok(s.CallAsync(ToolNames.ListPermittedActions, new() { ["item"] = item }));
        return [.. result.GetProperty("triggers").EnumerateArray().Select(t => t.GetString()!)];
    }

    [Theory]
    [MemberData(nameof(OpenLeaves))]
    public async Task A_human_is_offered_obsoleted_on_a_leaf_in_every_open_state(string type, string state)
    {
        _p.Vault.Add("AW-L-1", Leaf(type, state));

        (await Permitted("human", "AW-L-1")).ShouldContain("obsoleted");
    }

    [Theory]
    [InlineData("task", "done")]
    [InlineData("task", "obsolete")]
    [InlineData("code-review", "passed")]
    [InlineData("security-review", "obsolete")]
    public async Task A_human_is_offered_nothing_on_a_terminal_leaf(string type, string state)
    {
        _p.Vault.Add("AW-L-1", Leaf(type, state));

        (await Permitted("human", "AW-L-1")).ShouldNotContain("obsoleted");
    }

    [Theory]
    [MemberData(nameof(AgentRoles))]
    public async Task An_agent_role_cannot_obsolete_a_leaf_and_is_not_offered_it(string role, string type)
    {
        _p.Vault.Add("AW-L-1", Leaf(type, Initial(type)));
        var before = _p.Vault.Markdown("AW-L-1");

        (await Permitted(role, "AW-L-1")).ShouldNotContain("obsoleted");
        (await _p.Errors(_p.CallAsync(role, $"{role}-1", ToolNames.Submit, new() { ["item"] = "AW-L-1", ["trigger"] = "obsoleted", ["output"] = new Dictionary<string, object?>() })))
            .ShouldContain("role-denied");

        _p.Vault.Markdown("AW-L-1").ShouldBe(before);
    }

    [Fact]
    public async Task System_is_not_a_session_role()
    {
        var roles = await _p.As("human", "jo", ToolNames.GetRoles, []);

        roles.ToString().ShouldNotContain("\"system\"");
    }

    [Theory]
    [InlineData("task", "backlog")]
    [InlineData("code-review", "pending")]
    [InlineData("security-review", "pending")]
    public async Task A_human_obsoletes_an_unleased_leaf(string type, string state)
    {
        _p.Vault.Add("AW-L-1", Leaf(type, state));

        await Pipeline.Ok(_p.Submit("human", "jo", "AW-L-1", "obsoleted"));

        (await _p.Stored("AW-L-1")).State.Value.ShouldBe("obsolete");
    }

    [Theory]
    [InlineData("task", "backlog")]
    [InlineData("code-review", "pending")]
    [InlineData("security-review", "pending")]
    public async Task A_human_obsoletes_a_leaf_over_an_agents_lease_and_the_holders_next_write_is_refused(string type, string state)
    {
        _p.Vault.Add("AW-L-1", Leaf(type, state, Held));

        await Pipeline.Ok(_p.Submit("human", "jo", "AW-L-1", "obsoleted"));

        var stored = await _p.Stored("AW-L-1");
        stored.State.Value.ShouldBe("obsolete");
        stored.Lease.ShouldBeNull();
        (await _p.Errors(_p.Submit("dev", "d1", "AW-L-1", "submitted", new() { ["commit"] = "abc" }))).ShouldBe(["illegal-transition"]);
    }

    [Theory]
    [InlineData("dev", "task")]
    [InlineData("code-reviewer", "code-review")]
    [InlineData("security-reviewer", "security-review")]
    public async Task An_obsolete_leaf_is_never_offered_to_a_claimer(string role, string type)
    {
        _p.Vault.Add("AW-L-1", Leaf(type, "obsolete"));

        (await _p.Errors(_p.CallAsync(role, $"{role}-1", ToolNames.ClaimNext, new() { ["role"] = role }))).ShouldContain("no-ready-task");
        (await _p.As(role, $"{role}-1", ToolNames.ListReadyWork, new() { ["role"] = role })).ToString().ShouldNotContain("AW-L-1");
    }

    [Fact]
    public async Task An_agent_obsoleting_a_story_is_still_blocked_by_a_non_terminal_child()
    {
        _p.Vault.Add("AW-L-1", Leaf("task", "backlog"));

        (await _p.Errors(_p.Submit("dev", "d1", Story, "obsoleted"))).ShouldContain("rollup-blocked");

        (await _p.Stored(Story)).State.Value.ShouldBe("in-progress");
    }
}
