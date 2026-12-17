using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Mcp.Reading;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp;

// The omission rule through the shipped server composition: absent means none, listings keep their result list, falsy values stay.
public sealed class ReplyPruneServerTests
{
    private static async Task<JsonElement> Ok(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static async Task<TestServer> Start(string role = "dev")
    {
        var server = await TestServer.StartAsync(role);
        await server.SeedAsync("STORY-001", "open", "story");
        await server.SeedAsync("STORY-003", "working", "story");
        return server;
    }

    // TC14
    [Fact]
    public async Task TC14_a_quiet_submit_carries_no_created_moved_unfired_or_warnings()
    {
        await using var server = await Start();

        var reply = await Ok(server.CallAsync(ToolNames.Submit, new() { ["item"] = "STORY-003", ["output"] = new { }, ["trigger"] = "note" }));

        foreach (var key in new[] { "created", "moved", "unfired", "warnings" })
        {
            reply.TryGetProperty(key, out _).ShouldBeFalse(key);
        }

        reply.GetProperty("item").GetString().ShouldBe("STORY-003");
        reply.GetProperty("state").GetString().ShouldBe("working");
        reply.GetProperty("dryRun").GetBoolean().ShouldBeFalse();
    }

    // TC15
    [Fact]
    public async Task TC15_an_unassigned_root_item_has_no_assignee_or_parent_key()
    {
        await using var server = await Start();

        foreach (var include in new string[][] { [], ["assignee", "parent"] })
        {
            var reply = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001", ["include"] = include }));

            reply.TryGetProperty("assignee", out _).ShouldBeFalse();
            reply.TryGetProperty("parent", out _).ShouldBeFalse();
            reply.GetProperty("id").GetString().ShouldBe("STORY-001");
            reply.GetProperty("type").GetString().ShouldBe("story");
            reply.GetProperty("state").GetString().ShouldBe("open");
        }
    }

    // TC16
    [Fact]
    public async Task TC16_a_clean_reconcile_is_absent()
    {
        await using var server = await Start();

        var reply = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001", ["include"] = new[] { "reconcile" } }));

        reply.TryGetProperty("reconcile", out _).ShouldBeFalse();
    }

    // TC17
    [Fact]
    public async Task TC17_a_permitted_move_has_no_blockers_and_no_requires_carries_an_empty_list()
    {
        await using var server = await Start();

        var reply = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-003", ["include"] = new[] { "moves" } }));

        var moves = reply.GetProperty("moves").EnumerateArray().ToDictionary(m => m.GetProperty("trigger").GetString()!);
        moves["note"].GetProperty("permitted").GetBoolean().ShouldBeTrue();
        moves["note"].TryGetProperty("blockers", out _).ShouldBeFalse();
        moves["finish"].GetProperty("permitted").GetBoolean().ShouldBeFalse();
        moves["finish"].GetProperty("blockers").GetArrayLength().ShouldBeGreaterThan(0);
        // Hygiene (TestServer.CallAsync) already fails the call on any empty fields, binds or moveData inside requires.
    }

    // TC18
    [Fact]
    public async Task TC18_false_values_stay_in_replies()
    {
        await using var server = await Start();
        await server.SeedAsync("STORY-004", "working", "story", fields: new Dictionary<string, object?> { ["claimed-by"] = "other", ["lease-expires"] = "2020-01-01T00:00:00+00:00" });

        var query = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string> { ["type"] = "story" } }));
        var item = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-004" }));

        query.GetProperty("truncated").GetBoolean().ShouldBeFalse();
        item.GetProperty("lease").GetProperty("live").GetBoolean().ShouldBeFalse();
    }

    // TC21
    [Fact]
    public async Task TC21_an_empty_listing_keeps_its_result_key_and_never_the_other()
    {
        await using var server = await Start();

        var list = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string> { ["type"] = "nothing" } }));
        var counts = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string> { ["type"] = "nothing" }, ["groupBy"] = "state" }));

        list.GetProperty("items").GetArrayLength().ShouldBe(0);
        list.TryGetProperty("counts", out _).ShouldBeFalse();
        counts.GetProperty("counts").GetArrayLength().ShouldBe(0);
        counts.TryGetProperty("items", out _).ShouldBeFalse();
    }

    // TC21 (operator tools)
    [Fact]
    public async Task TC21_empty_operator_listings_keep_their_result_key()
    {
        await using var server = await TestServer.StartAsync("human", config: TestServer.OperatorConfig());

        (await Ok(server.CallAsync(ToolNames.CheckRelations))).GetProperty("findings").GetArrayLength().ShouldBe(0);
        (await Ok(server.CallAsync(ToolNames.ListPendingPlans))).GetProperty("items").GetArrayLength().ShouldBe(0);
        (await Ok(server.CallAsync(ToolNames.ResumePlans))).GetProperty("plans").GetArrayLength().ShouldBe(0);
    }

    // TC21 (creates)
    [Fact]
    public async Task TC21_creates_for_a_role_that_creates_nothing_is_an_empty_items_list()
    {
        await using var server = await TestServer.StartAsync("pm");

        var reply = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["view"] = "creates" }));

        reply.GetRawText().ShouldBe("""{"items":[]}""");
    }

    // TC26
    [Fact]
    public void TC26_a_reply_with_an_empty_key_fails_the_guard()
    {
        Should.Throw<Exception>(() => ReplyHygiene.ShouldHaveNoEmptyKeys("""{"x":[]}""", "query_work_items"));
    }
}
