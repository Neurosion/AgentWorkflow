using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Reporting;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reporting;

// Reporting tools end to end over the sample kanban and the fake vault.
public class ReportToolsTests
{
    private const string StoryHistory = """
        transitions:
          - {from: backlog, to: defined, role: business-analyst, actor: ba-1, at: 2026-09-01T10:00:00Z}
          - {from: test-planned, to: in-progress, role: dev, actor: dev-1, at: 2026-09-10T10:00:00Z}
        """;

    private readonly FakeVault _vault = new FakeVault()
        .Add("AW-US-1", Notes.Typed("story", "in-progress", StoryHistory))
        .Add("AW-US-1-T1", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\"\nlease:\n  owner: dev-9\n  expires: 2099-01-01T00:00:00Z"))
        .Add("AW-US-1-T2", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\"\nlease:\n  owner: dev-8\n  expires: 2020-01-01T00:00:00Z"));

    private static FakeVault WithReviewedStory() => new FakeVault()
        .Add("AW-US-2", Notes.Typed("story", "in-review"))
        .Add("AW-US-2-T1", Notes.Typed("task", "backlog", "parent: \"[[AW-US-2]]\""));

    private Task<TestServer> Start(string role = "dev", int? maxItems = null, FakeVault? vault = null)
    {
        var config = TestServer.Config();
        if (maxItems is { } max)
        {
            config["Reporting:MaxItems"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return TestServer.StartAsync(role, replace: s => s.AddSingleton(new HttpClient((vault ?? _vault).Handler)), config: config);
    }

    private static async Task<JsonElement> Ok(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static IEnumerable<string?> Strings(JsonElement array, string property) =>
        array.EnumerateArray().Select(e => e.GetProperty(property).GetString());

    [Fact]
    public async Task Item_state_shows_position_lease_moves_with_blockers_children_and_ranged_history()
    {
        await using var server = await Start();

        var task = await Ok(server.CallAsync(ToolNames.WorkflowState, new() { ["item_id"] = "AW-US-1-T1" }));

        task.GetProperty("state").GetString().ShouldBe("backlog");
        task.GetProperty("stage").GetString().ShouldBe("dev");
        task.GetProperty("lease").GetProperty("holder").GetString().ShouldBe("dev-9");
        task.GetProperty("lease").GetProperty("live").GetBoolean().ShouldBeTrue();
        var submitted = task.GetProperty("moves").EnumerateArray().Single(m => m.GetProperty("trigger").GetString() == "submitted");
        submitted.GetProperty("to").GetString().ShouldBe("in-review");
        submitted.GetProperty("permitted").GetBoolean().ShouldBeFalse();
        Strings(submitted.GetProperty("blockers"), "code").ShouldBe(["lease-held"]);
        var requires = submitted.GetProperty("requires");
        requires.GetProperty("schema").GetString().ShouldBe("schemas/task-backlog.json");
        requires.GetProperty("keys").EnumerateArray().Select(k => k.GetString()).ShouldContain("activities");
        Strings(task.GetProperty("claimBlockers"), "code").ShouldContain("lease-held");

        var story = await Ok(server.CallAsync(ToolNames.WorkflowState, new() { ["item_id"] = "AW-US-1", ["from"] = "2026-09-05" }));
        Strings(story.GetProperty("children"), "id").ShouldBe(["AW-US-1-T1", "AW-US-1-T2"], ignoreOrder: true);
        Strings(story.GetProperty("history"), "to").ShouldBe(["in-progress"]);
        story.TryGetProperty("claimBlockers", out _).ShouldBeFalse();
        _vault.Writes.ShouldBeEmpty();
    }

    // TC26
    [Fact]
    public async Task Check_relations_reports_a_dangling_link_as_a_relation_check_view()
    {
        var vault = new FakeVault().Add("AW-US-1", Notes.Typed("story", "in-progress", "depends-on: [\"[[AW-US-9]]\"]"));
        await using var server = await Start(vault: vault);

        var view = (await Ok(server.CallAsync(ToolNames.CheckRelations, []))).Deserialize<RelationCheckView>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        view.Findings.ShouldBe([new RelationFindingView("dangling-relation", "AW-US-1", "in-progress", "AW-US-9", "depends-on")]);
        vault.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task Child_gate_blocks_a_move()
    {
        await using var server = await Start("human", vault: WithReviewedStory());

        var story = await Ok(server.CallAsync(ToolNames.WorkflowState, new() { ["item_id"] = "AW-US-2" }));

        var approved = story.GetProperty("moves").EnumerateArray().Single(m => m.GetProperty("trigger").GetString() == "approved");
        approved.GetProperty("permitted").GetBoolean().ShouldBeFalse();
        var blocker = approved.GetProperty("blockers").EnumerateArray().ShouldHaveSingleItem();
        blocker.GetProperty("code").GetString().ShouldBe("rollup-blocked");
        blocker.GetProperty("target").GetString().ShouldBe("AW-US-2-T1");
    }

    [Fact]
    public async Task Store_state_counts_per_type_and_state_splits_leases_and_lists_transitions_in_range()
    {
        await using var server = await Start();

        var report = await Ok(server.CallAsync(ToolNames.WorkflowSummary, new() { ["to"] = "2026-09-01T23:59:59Z" }));

        report.GetProperty("truncated").GetBoolean().ShouldBeFalse();
        report.GetProperty("scanned").GetInt32().ShouldBe(3);
        var counts = report.GetProperty("counts").EnumerateArray().ToDictionary(c => c.GetProperty("type").GetString()!, c => c.GetProperty("states"));
        counts["story"].GetProperty("in-progress").GetInt32().ShouldBe(1);
        counts["story"].GetProperty("done").GetInt32().ShouldBe(0);
        counts["task"].GetProperty("backlog").GetInt32().ShouldBe(2);
        Strings(report.GetProperty("liveLeases"), "id").ShouldBe(["AW-US-1-T1"]);
        Strings(report.GetProperty("expiredLeases"), "id").ShouldBe(["AW-US-1-T2"]);
        var transition = report.GetProperty("transitions").EnumerateArray().ShouldHaveSingleItem();
        transition.GetProperty("item").GetString().ShouldBe("AW-US-1");
        transition.GetProperty("to").GetString().ShouldBe("defined");
    }

    [Fact]
    public async Task Send_backs_are_reported_per_stage_and_per_item_over_the_store()
    {
        var vault = new FakeVault().Add("AW-US-4-T1", Notes.Typed("task", "in-review", """
            parent: "[[AW-US-1]]"
            activities:
              - kind: review-pass
                outcome: findings
                actor: reviewer-1
                at: 2026-10-04T09:00:00Z
                findings:
                  - title: "[blocker] vacuous test"
                    text: never fails
            transitions:
              - {from: in-review, to: backlog, role: reviewer, actor: reviewer-1, at: 2026-10-04T09:00:00Z}
            """)).Add("AW-US-4-T2", Notes.Typed("task", "backlog", "parent: \"[[AW-US-1]]\""));
        await using var server = await Start(vault: vault);

        var all = await Ok(server.CallAsync(ToolNames.WorkflowSendBacks));
        var stage = all.GetProperty("byStage").EnumerateArray().ShouldHaveSingleItem();
        (stage.GetProperty("type").GetString(), stage.GetProperty("stage").GetString(), stage.GetProperty("count").GetInt32()).ShouldBe(("task", "in-review", 1));
        all.GetProperty("byItem").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString().ShouldBe("AW-US-4-T1");

        var none = await Ok(server.CallAsync(ToolNames.WorkflowSendBacks, new() { ["item_id"] = "AW-US-4-T2" }));
        none.GetProperty("byItem").EnumerateArray().ShouldHaveSingleItem().GetProperty("count").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task Store_state_beyond_the_cap_is_flagged_truncated()
    {
        await using var server = await Start(maxItems: 1);

        var report = await Ok(server.CallAsync(ToolNames.WorkflowSummary));

        report.GetProperty("truncated").GetBoolean().ShouldBeTrue();
        report.GetProperty("scanned").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task From_after_to_is_rejected()
    {
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.WorkflowSummary, new() { ["from"] = "2026-09-10", ["to"] = "2026-09-01" });

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("rejected");
    }

    [Fact]
    public async Task Malformed_date_is_rejected()
    {
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.WorkflowSummary, new() { ["from"] = "not-a-date" });

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("rejected");
    }

    [Fact]
    public async Task Get_workflow_serves_mermaid_and_json_and_unknown_type_is_not_found()
    {
        await using var server = await Start("human");

        var mermaid = await Ok(server.CallAsync(ToolNames.GetWorkflowDiagram, new() { ["type"] = "flag" }));
        mermaid.GetProperty("diagrams")[0].GetProperty("mermaid").GetString()!.ShouldStartWith("stateDiagram-v2\n    [*] --> open\n");

        var outline = await Ok(server.CallAsync(ToolNames.GetWorkflow));
        Strings(outline.GetProperty("types"), "name").ShouldContain("story");
        outline.GetProperty("types")[0].TryGetProperty("gates", out _).ShouldBeFalse();
        outline.GetProperty("detail").GetString()!.ShouldContain("full=true");

        var json = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["full"] = true }));
        Strings(json.GetProperty("types"), "name").ShouldContain("story");
        json.GetProperty("types")[0].TryGetProperty("gates", out _).ShouldBeTrue();

        var one = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "flag", ["full"] = true }));
        Strings(one.GetProperty("types"), "name").ShouldBe(["flag"]);

        foreach (var full in new[] { false, true })
        {
            var missing = await server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "epic", ["full"] = full });
            missing.IsError.ShouldBe(true);
            TestServer.Json(missing).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe("not-found");
        }
    }

    // Structured result chars on kanban.reviewed, measured 2026-10-04: outline 15,793 (27.6% of the 57,300 spec baseline), full 40,972. Ceiling 35% of 57,300.
    [Fact]
    public async Task Default_get_workflow_stays_within_the_recorded_share_of_the_full_payload()
    {
        const int Baseline = 57_300;
        const double Ceiling = 0.35;
        var config = TestServer.Config();
        config["Workflows:default:Path"] = Path.Combine(WorkflowYaml.SampleDir, "kanban.reviewed.workflow.yaml");
        config["Commands:Path"] = Path.Combine(WorkflowYaml.SampleDir, "commands.yaml");
        config["Worktree:RepoRoot"] = AgentWorkflow.Tests.Architecture.SourceTree.Root;
        await using var server = await TestServer.StartAsync("dev", config: config, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)));

        var outline = (await Ok(server.CallAsync(ToolNames.GetWorkflow))).GetRawText().Length;
        var full = (await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["full"] = true }))).GetRawText().Length;

        outline.ShouldBeLessThanOrEqualTo((int)(Baseline * Ceiling));
        outline.ShouldBeLessThan(full);
    }
}
