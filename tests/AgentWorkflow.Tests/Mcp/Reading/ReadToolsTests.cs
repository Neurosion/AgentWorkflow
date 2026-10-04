using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Read tools end to end: MCP client → filters → use cases → Obsidian reader → fake vault.
public class ReadToolsTests
{
    private const string Story = """
        ---
        type: story
        status: in-progress
        title: Read path
        ---
        # AW-US-1 - Read path

        ## Description

        Whole note.

        ## Technical Direction

        Use the reader.

        ## Test Plan

        TP-1.
        """;

    private readonly FakeVault _vault = new FakeVault()
        .Add("AW-US-1", Story)
        .Add("AW-US-1-T1", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\"\ndepends-on: [\"[[AW-US-1-T0]]\"]"))
        .Add("AW-US-2", Notes.Typed("story", "in-progress"));

    private Task<TestServer> Start(string role = "dev") =>
        TestServer.StartAsync(role, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)));

    private static async Task<JsonElement> Ok(Task<ModelContextProtocol.Protocol.CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    [Fact]
    public async Task Get_work_item_returns_type_parent_children_and_reconcile()
    {
        await using var server = await Start();

        var story = await Ok(server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1" }));

        story.GetProperty("type").GetString().ShouldBe("story");
        story.GetProperty("children")[0].GetProperty("id").GetString().ShouldBe("AW-US-1-T1");
        story.GetProperty("children")[0].GetProperty("type").GetString().ShouldBe("task");
        story.GetProperty("children")[0].GetProperty("state").GetString().ShouldBe("backlog");
        story.GetProperty("reconcile").GetProperty("warnings")[0].GetProperty("code").GetString().ShouldBe("untracked-history");
        story.TryGetProperty("sections", out _).ShouldBeFalse();

        var task = await Ok(server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1-T1" }));
        task.GetProperty("parent").GetString().ShouldBe("AW-US-1");
        task.GetProperty("relations")[0].GetProperty("kind").GetString().ShouldBe("depends-on");
        _vault.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task Query_by_type_and_parent_and_unsupported_field_fails_loudly()
    {
        await using var server = await Start();

        var hits = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string> { ["type"] = "task", ["parent"] = "AW-US-1" } }));
        hits.GetProperty("items").EnumerateArray().Select(h => h.GetProperty("id").GetString()).ShouldBe(["AW-US-1-T1"]);

        var unsupported = await server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string> { ["colour"] = "red" } });
        unsupported.IsError.ShouldBe(true);
        var violation = TestServer.Json(unsupported).GetProperty("violations")[0];
        violation.GetProperty("code").GetString().ShouldBe("not-supported");
        violation.GetProperty("target").GetString().ShouldBe("field:colour");
    }

    [Fact]
    public async Task Get_context_returns_the_stage_projection_and_declared_parent_sections_only()
    {
        await using var server = await Start();

        var context = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "AW-US-1-T1", ["stage"] = "backlog" }));

        var parent = context.GetProperty("parent");
        parent.GetProperty("id").GetString().ShouldBe("AW-US-1");
        parent.TryGetProperty("sections", out _).ShouldBeFalse();
        parent.GetProperty("index").EnumerateArray().Select(e => (e.GetProperty("name").GetString(), e.GetProperty("chars").GetInt32()))
            .ShouldBe([("Technical Direction", "Use the reader.".Length), ("Test Plan", "TP-1.".Length)]);
    }

    [Fact]
    public async Task Get_context_returns_the_last_review_after_the_send_back_is_resolved()
    {
        _vault.Add("AW-US-4-T1", Notes.Typed("task", "in-review", """
            parent: "[[AW-US-1]]"
            activities:
              - kind: review-pass
                outcome: findings
                note: nit on naming
                actor: reviewer-1
                at: 2026-10-04T09:00:00Z
                resolved-at: 2026-10-04T10:00:00Z
                findings:
                  - title: "[blocker] vacuous test"
                    text: never fails
            """));
        await using var server = await Start();

        var context = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "AW-US-4-T1", ["stage"] = "in-review" }));

        context.GetProperty("feedback").GetArrayLength().ShouldBe(0);
        var last = context.GetProperty("lastReview");
        last.GetProperty("note").GetString().ShouldBe("nit on naming");
        last.GetProperty("findings")[0].GetProperty("title").GetString().ShouldBe("[blocker] vacuous test");
    }

    [Fact]
    public async Task Get_context_fetches_one_declared_parent_section_and_refuses_the_rest()
    {
        await using var server = await Start();

        var fetched = await Ok(server.CallAsync(ToolNames.GetContext,
            new() { ["item"] = "AW-US-1-T1", ["stage"] = "backlog", ["section"] = "Test Plan", ["parent"] = true }));
        fetched.GetProperty("section").GetProperty("name").GetString().ShouldBe("Test Plan");
        fetched.GetProperty("section").GetProperty("text").GetString().ShouldBe("TP-1.");

        var refused = await server.CallAsync(ToolNames.GetContext,
            new() { ["item"] = "AW-US-1-T1", ["stage"] = "backlog", ["section"] = "Description", ["parent"] = true });
        refused.IsError.ShouldBe(true);
        TestServer.Json(refused).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("section-not-readable");
        _vault.Writes.ShouldBeEmpty();
    }

    // Measured 2026-10-04 on kanban.reviewed: index payload is 193 chars (1.8% of the 11,000-char baseline); ceiling 10%.
    [Fact]
    public async Task Dev_task_context_stays_within_a_tenth_of_the_inline_baseline()
    {
        const int Baseline = 11_000;
        var big = new string('x', 5_000);
        _vault.Add("AW-US-3", Story.Replace("Use the reader.", big).Replace("TP-1.", big))
            .Add("AW-US-3-T1", Notes.Typed("task", "backlog", "parent: \"[[AW-US-3]]\""));
        var config = TestServer.Config();
        config["Workflows:default:Path"] = Path.Combine(WorkflowYaml.SampleDir, "kanban.reviewed.workflow.yaml");
        config["Commands:Path"] = Path.Combine(WorkflowYaml.SampleDir, "commands.yaml");
        config["Worktree:RepoRoot"] = AgentWorkflow.Tests.Architecture.SourceTree.Root;
        await using var server = await TestServer.StartAsync("dev", config: config, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)));

        var result = await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "AW-US-3-T1", ["stage"] = "backlog" });

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        var chars = TestServer.Json(result).GetRawText().Length;
        chars.ShouldBeLessThanOrEqualTo(Baseline / 10);
        TestServer.Json(result).GetProperty("parent").GetProperty("index")[0].GetProperty("chars").GetInt32().ShouldBe(5_000);
    }

    [Fact]
    public async Task Derived_state_and_permitted_actions_answer_for_the_item()
    {
        await using var server = await Start("qa");

        var derived = await Ok(server.CallAsync(ToolNames.GetDerivedState, new() { ["item"] = "AW-US-1" }));
        derived.GetProperty("derived").GetArrayLength().ShouldBe(0);

        // AW-US-1's open task gates obsoleting it; childless AW-US-2 isn't gated.
        var gated = await Ok(server.CallAsync(ToolNames.ListPermittedActions, new() { ["item"] = "AW-US-1" }));
        gated.GetProperty("role").GetString().ShouldBe("qa");
        gated.GetProperty("triggers").GetArrayLength().ShouldBe(0);
        var permitted = await Ok(server.CallAsync(ToolNames.ListPermittedActions, new() { ["item"] = "AW-US-2" }));
        permitted.GetProperty("triggers").EnumerateArray().Select(t => t.GetString()).ShouldBe(["obsoleted"]);
    }

    [Fact]
    public async Task Unknown_item_is_a_not_found_tool_error()
    {
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.GetDerivedState, new() { ["item"] = "AW-US-9" });

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("not-found");
    }
}
