using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// Enforcement tools end to end: MCP client → filters → use cases → Obsidian reader, writer and allocator → fake vault.
public class EnforcementToolsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly FakeVault _vault = new FakeVault()
        .Add("AW-US-1", Notes.Typed("story", "in-progress"))
        .Add("AW-US-1-T1", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\""))
        .Add("AW-US-1-T2", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\""));

    private Task<TestServer> Start(string role = "dev", string actor = "dev-1") =>
        TestServer.StartAsync(role, actor, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)));

    private async Task<WorkItem> Stored(string id) => (await _vault.Reader().GetAsync(new(id), Ct))!.Value;

    private static async Task<JsonElement> Ok(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static async Task<string> ErrorCode(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldBe(true);
        return TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString()!;
    }

    // TP-292: sibling claims write only their own notes. Sequential: FakeVault isn't thread-safe, and a race for one item is TP-107's 412.
    [Fact]
    public async Task Two_agents_claim_two_siblings_and_the_parent_is_untouched()
    {
        var story = _vault.Markdown("AW-US-1");
        await using var first = await Start(actor: "dev-1");
        await using var second = await Start(actor: "dev-2");

        var claims = new[]
        {
            await Ok(first.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" })),
            await Ok(second.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" })),
        };

        claims.Select(c => c.GetProperty("item").GetString()).ShouldBe(["AW-US-1-T1", "AW-US-1-T2"]);
        (await Stored("AW-US-1-T1")).Lease.ShouldNotBeNull();
        (await Stored("AW-US-1-T2")).Lease.ShouldNotBeNull();
        _vault.Markdown("AW-US-1").ShouldBe(story);
    }

    [Fact]
    public async Task No_ready_task_writes_nothing()
    {
        await using var server = await Start("business-analyst", "ba-1");

        (await ErrorCode(server.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "business-analyst" }))).ShouldBe("no-ready-task");
        _vault.Writes.ShouldBeEmpty();
    }

    // TP-112, TP-291: numbered from the item's counter; the item note gets only next-child.
    [Fact]
    public async Task Raise_flag_twice_numbers_flags_and_leaves_the_item_state_and_lease()
    {
        await using var server = await Start();
        var before = await Stored("AW-US-1-T1");

        var first = await Ok(server.CallAsync(ToolNames.RaiseFlag, new() { ["item"] = "AW-US-1-T1", ["category"] = "design-gap", ["text"] = "Gap." }));
        var second = await Ok(server.CallAsync(ToolNames.RaiseFlag, new() { ["item"] = "AW-US-1-T1", ["category"] = "design-gap", ["text"] = "Another." }));

        first.GetProperty("flag").GetString().ShouldBe("AW-US-1-T1-F1");
        second.GetProperty("flag").GetString().ShouldBe("AW-US-1-T1-F2");
        var flag = await Stored("AW-US-1-T1-F1");
        (flag.Type.Value, flag.State.Value, flag.Parent!.Value).ShouldBe(("flag", "open", "AW-US-1-T1"));
        var after = await Stored("AW-US-1-T1");
        (after.State, after.Lease).ShouldBe((before.State, before.Lease));
        _vault.Writes.Where(w => w.Method == HttpMethod.Patch).ShouldAllBe(w => w.Body.Contains("next-child"));
    }

    // TP-113, TP-114: ask parks; the human answer returns the item to its stage for the holder.
    [Fact]
    public async Task Ask_then_answer_round_trips_through_the_park_state()
    {
        await using (var dev = await Start())
        {
            (await Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" }))).GetProperty("item").GetString().ShouldBe("AW-US-1-T1");
            var asked = await Ok(dev.CallAsync(ToolNames.AskDecision, new() { ["item"] = "AW-US-1-T1", ["question"] = "Which store?", ["options"] = new[] { "a", "b" } }));
            asked.GetProperty("state").GetString().ShouldBe("awaiting-human");
            (await ErrorCode(dev.CallAsync(ToolNames.AnswerDecision, new() { ["item"] = "AW-US-1-T1", ["answer"] = "a" }))).ShouldBe("role-denied");
        }

        await using (var human = await Start("human", "james"))
        {
            (await Ok(human.CallAsync(ToolNames.AnswerDecision, new() { ["item"] = "AW-US-1-T1", ["answer"] = "a" })))
                .GetProperty("state").GetString().ShouldBe("backlog");
        }

        var item = await Stored("AW-US-1-T1");
        item.Decisions.ShouldHaveSingleItem().Answer.ShouldBe("a");
        item.Lease!.Owner.Value.ShouldBe("dev-1");
        item.Transitions.Select(t => t.To.Value).ShouldBe(["awaiting-human", "backlog"]);
    }

    // F-27
    [Fact]
    public async Task Blank_decision_text_is_schema_invalid()
    {
        await using var server = await Start();

        (await ErrorCode(server.CallAsync(ToolNames.AskDecision, new() { ["item"] = "AW-US-1-T1", ["question"] = " " }))).ShouldBe("schema-invalid");
        _vault.Writes.ShouldBeEmpty();
    }
}
