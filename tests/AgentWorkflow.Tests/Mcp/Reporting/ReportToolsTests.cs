using System.Text.Json;
using AgentWorkflow.Mcp;
using AgentWorkflow.Tests.Mcp.Reading;
using ModelContextProtocol.Protocol;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Reporting;

// Reporting tools over the wire on the server fixture. Item state, relation checks, summary counts, send-backs and the
// definition views' content belong to EngineReadSeamTests; these cover what only the shipped composition adds: the scan cap
// from Reporting:MaxItems, argument rejection, the view split by role and the size budget.
public class ReportToolsTests
{
    private static async Task<JsonElement> Ok(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static IEnumerable<string?> Strings(JsonElement array, string property) =>
        array.EnumerateArray().Select(e => e.GetProperty(property).GetString());

    private static async Task<TestServer> OperatorServer(int? maxItems = null)
    {
        var config = TestServer.OperatorConfig();
        if (maxItems is { } max)
        {
            config["Reporting:MaxItems"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var server = await TestServer.StartAsync("human", config: config);
        await server.SeedAsync("STORY-001", "open", "story");
        await server.SeedAsync("STORY-002", "review", "story");
        return server;
    }

    [Fact]
    public async Task Store_state_beyond_the_cap_is_flagged_truncated()
    {
        await using var server = await OperatorServer(maxItems: 1);

        var report = await Ok(server.CallAsync(ToolNames.WorkflowSummary));

        report.GetProperty("truncated").GetBoolean().ShouldBeTrue();
        report.GetProperty("scanned").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task Store_state_within_the_cap_scans_every_item()
    {
        await using var server = await OperatorServer();

        var report = await Ok(server.CallAsync(ToolNames.WorkflowSummary));

        report.GetProperty("truncated").GetBoolean().ShouldBeFalse();
        report.GetProperty("scanned").GetInt32().ShouldBe(2);
    }

    [Fact]
    public async Task From_after_to_is_rejected()
    {
        await using var server = await OperatorServer();

        var result = await server.CallAsync(ToolNames.WorkflowSummary, new() { ["from"] = "2026-09-10", ["to"] = "2026-09-01" });

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("rejected");
    }

    [Fact]
    public async Task Malformed_date_is_rejected()
    {
        await using var server = await OperatorServer();

        var result = await server.CallAsync(ToolNames.WorkflowSummary, new() { ["from"] = "not-a-date" });

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("rejected");
    }

    [Fact]
    public async Task Get_workflow_serves_outline_full_and_diagram_and_unknown_type_is_not_found()
    {
        await using var server = await TestServer.StartAsync("human");

        var outline = await Ok(server.CallAsync(ToolNames.GetWorkflow));
        Strings(outline.GetProperty("types"), "name").ShouldBe(["story", "decision"], ignoreOrder: true);
        outline.GetProperty("types")[0].TryGetProperty("gates", out _).ShouldBeFalse();
        outline.GetProperty("types")[0].TryGetProperty("transitions", out _).ShouldBeFalse();
        var typed = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "story" }));
        typed.GetProperty("types")[0].GetProperty("transitions").GetArrayLength().ShouldBeGreaterThan(0);

        var full = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["view"] = "full" }));
        Strings(full.GetProperty("types"), "name").ShouldContain("story");

        var one = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "decision", ["view"] = "full" }));
        Strings(one.GetProperty("types"), "name").ShouldBe(["decision"]);

        var diagram = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "decision", ["view"] = "diagram" }));
        diagram.GetProperty("diagrams")[0].GetProperty("mermaid").GetString()!.ShouldContain("open --> answered");

        foreach (var view in new[] { "outline", "full", "diagram" })
        {
            var missing = await server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "epic", ["view"] = view });
            missing.IsError.ShouldBe(true);
            TestServer.Json(missing).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("not-found");
        }
    }

    // The default call is a type index; one type's outline is what an orchestrator reads next. Budgets are the same
    // fractions of the 57,300-char spec baseline the kanban sample was held to.
    [Fact]
    public async Task Default_get_workflow_is_a_small_index_and_one_types_outline_stays_small()
    {
        const int Baseline = 57_300;
        await using var server = await TestServer.StartAsync("human");

        var index = (await Ok(server.CallAsync(ToolNames.GetWorkflow))).GetRawText().Length;
        var story = (await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "story" }))).GetRawText().Length;
        var full = (await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["view"] = "full" }))).GetRawText().Length;

        index.ShouldBeLessThanOrEqualTo((int)(Baseline * 0.03));
        story.ShouldBeLessThanOrEqualTo((int)(Baseline * 0.12));
        story.ShouldBeLessThan(full);
    }
}
