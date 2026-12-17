using System.Text.Json;
using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Read tools end to end over the wire: MCP client -> filters -> engine reader -> file store. The view shapes themselves belong to
// EngineReadSeamTests; these check the tools answer on the shipped server composition.
public sealed class ReadToolsTests : IDisposable
{
    private const string ContextYaml = """
        roles: [dev, qa]
        parts:
          description: {type: string, contentMediaType: text/plain, title: Description}
          technical-direction: {type: string, contentMediaType: text/plain, title: Technical Direction}
          test-plan: {type: string, contentMediaType: text/plain, title: Test Plan}
          brief: {type: string, contentMediaType: text/plain, title: Brief}
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  archive: {roles: dev, to: archived}
              archived: {}
          task:
            initial: backlog
            states:
              backlog:
                context: {parent: [technical-direction, test-plan], parts: [brief]}
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
              done: {}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-readtools").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task<JsonElement> Ok(Task<ModelContextProtocol.Protocol.CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    // Section parts by heading; each is stored under its part name (the heading, kebab-cased).
    private static Dictionary<string, object?> SectionsOf(params (string Heading, string Text)[] items) =>
        items.ToDictionary(i => i.Heading.ToLowerInvariant().Replace(' ', '-'), i => (object?)i.Text);

    // The shared fixture workflow with one story at each of two states.
    private static async Task<TestServer> Start(string role = "dev")
    {
        var server = await TestServer.StartAsync(role);
        await server.SeedAsync("STORY-001", "open", "story");
        await server.SeedAsync("STORY-002", "review", "story");
        return server;
    }

    private async Task<TestServer> StartContext()
    {
        var path = Path.Combine(_dir, "workflow.yaml");
        File.WriteAllText(path, ContextYaml);
        var server = await TestServer.StartAsync("dev", config: TestServer.Config(path));
        await server.SeedAsync("S1", "open", "story", fields: SectionsOf(("Description", "Whole note."), ("Technical Direction", "Use the reader."), ("Test Plan", "Case 1.")));
        await server.SeedAsync("S1-T1", "backlog", "task", "S1", SectionsOf(("Brief", "Build it")));
        return server;
    }

    [Fact]
    public async Task Get_item_returns_type_state_and_the_moves_the_caller_may_make()
    {
        await using var server = await Start();

        var story = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001", ["include"] = new[] { "role", "moves" } }));

        story.GetProperty("type").GetString().ShouldBe("story");
        story.GetProperty("state").GetString().ShouldBe("open");
        story.GetProperty("role").GetString().ShouldBe("dev");
        story.GetProperty("moves").EnumerateArray().Where(m => m.GetProperty("permitted").GetBoolean()).Select(m => m.GetProperty("trigger").GetString())
            .ShouldBe(["claim"]);
    }

    [Fact]
    public async Task Query_by_type_and_state_and_unsupported_field_fails_loudly()
    {
        await using var server = await Start();

        var hits = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string> { ["type"] = "story", ["status"] = "review" } }));
        hits.GetProperty("items").EnumerateArray().Select(h => h.GetProperty("id").GetString()).ShouldBe(["STORY-002"]);

        var unsupported = await server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string> { ["colour"] = "red" } });
        unsupported.IsError.ShouldBe(true);
        var violation = TestServer.Json(unsupported).GetProperty("violations")[0];
        violation.GetProperty("code").GetString().ShouldBe("not-supported");
        violation.GetProperty("target").GetString().ShouldBe("colour");
    }

    [Fact]
    public async Task Query_ready_lists_only_work_the_caller_could_claim_and_group_by_counts_over_the_wire()
    {
        await using var server = await Start();

        var ready = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["ready"] = true }));
        var counts = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string> { ["type"] = "story" }, ["groupBy"] = "state" }));

        var row = ready.GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        (row.GetProperty("id").GetString(), row.GetProperty("held").GetBoolean()).ShouldBe(("STORY-001", false));
        ready.GetProperty("truncated").GetBoolean().ShouldBeFalse();
        counts.GetProperty("counts").EnumerateArray().Select(c => (c.GetProperty("key").GetString(), c.GetProperty("count").GetInt32()))
            .ShouldBe([("open", 1), ("review", 1)], ignoreOrder: true);
    }

    [Fact]
    public async Task Get_context_returns_the_stage_projection_and_declared_parent_parts_only()
    {
        await using var server = await StartContext();

        var context = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "S1-T1", ["stage"] = "backlog" }));

        context.GetProperty("parts").GetProperty("brief").GetString().ShouldBe("Build it");
        var parent = context.GetProperty("parent");
        parent.GetProperty("id").GetString().ShouldBe("S1");
        parent.TryGetProperty("parts", out _).ShouldBeFalse();
        parent.GetProperty("index").EnumerateArray().Select(e => (e.GetProperty("name").GetString(), e.GetProperty("chars").GetInt32()))
            .ShouldBe([("technical-direction", "Use the reader.".Length), ("test-plan", "Case 1.".Length)]);
    }

    [Fact]
    public async Task Get_context_fetches_one_declared_parent_part_and_refuses_the_rest()
    {
        await using var server = await StartContext();

        var fetched = await Ok(server.CallAsync(ToolNames.GetContext,
            new() { ["item"] = "S1-T1", ["stage"] = "backlog", ["part"] = "test-plan", ["parent"] = true }));
        fetched.GetProperty("part").GetProperty("name").GetString().ShouldBe("test-plan");
        fetched.GetProperty("part").GetProperty("text").GetString().ShouldBe("Case 1.");

        var refused = await server.CallAsync(ToolNames.GetContext,
            new() { ["item"] = "S1-T1", ["stage"] = "backlog", ["part"] = "description", ["parent"] = true });
        refused.IsError.ShouldBe(true);
        TestServer.Json(refused).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("part-not-readable");
    }

    // The parent's bodies stay out of the answer: only an index of names and sizes travels, so a big parent costs a tenth at most.
    [Fact]
    public async Task Task_context_stays_within_a_tenth_of_the_inline_baseline()
    {
        const int Baseline = 11_000;
        var big = new string('x', 5_000);
        var path = Path.Combine(_dir, "workflow.yaml");
        File.WriteAllText(path, ContextYaml);
        await using var server = await TestServer.StartAsync("dev", config: TestServer.Config(path));
        await server.SeedAsync("S3", "open", "story", fields: SectionsOf(("Technical Direction", big), ("Test Plan", big)));
        await server.SeedAsync("S3-T1", "backlog", "task", "S3");

        var result = await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "S3-T1", ["stage"] = "backlog" });

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        TestServer.Json(result).GetRawText().Length.ShouldBeLessThanOrEqualTo(Baseline / 10);
        TestServer.Json(result).GetProperty("parent").GetProperty("index")[0].GetProperty("chars").GetInt32().ShouldBe(5_000);
    }

    [Fact]
    public async Task Permitted_moves_answer_for_the_callers_role()
    {
        await using var server = await Start("qa");

        var inReview = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-002", ["include"] = new[] { "role", "moves" } }));
        var open = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001", ["include"] = new[] { "role", "moves" } }));

        inReview.GetProperty("role").GetString().ShouldBe("qa");
        inReview.GetProperty("moves").EnumerateArray().Where(m => m.GetProperty("permitted").GetBoolean()).Select(m => m.GetProperty("trigger").GetString()).ShouldBe(["claim"]);
        open.TryGetProperty("moves", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Unknown_item_is_a_not_found_tool_error()
    {
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-999" });

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("not-found");
    }
}
