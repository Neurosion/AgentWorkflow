using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// claim_next then submit through the production composition against the fake vault, sample kanban.
public class SubmitToolsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private const string Story = "AW-US-1";

    private readonly FakeVault _vault = new();

    private Task<TestServer> Start(string role, string actor) =>
        TestServer.StartAsync(role, actor, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)));

    private async Task<WorkItem> Stored(string id) => (await _vault.Reader().GetAsync(new(id), Ct))!.Value;

    private static async Task<JsonElement> Ok(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static async Task<string> ClaimAndSubmit(TestServer server, string role, Dictionary<string, object?> output)
    {
        var item = (await Ok(server.CallAsync(ToolNames.ClaimNext, new() { ["role"] = role }))).GetProperty("item").GetString()!;
        (await Ok(server.CallAsync(ToolNames.Submit, new() { ["item"] = item, ["output"] = output }))).GetProperty("item").GetString().ShouldBe(item);
        return item;
    }

    // UC-4, E3: the story's business-analyst stage writes its sections and moves the story on, lease released.
    [Fact]
    public async Task Story_moves_through_its_backlog_stage_by_submit()
    {
        _vault.Add(Story, Notes.Typed("story", "backlog"));
        await using var server = await Start("business-analyst", "ba-1");

        await ClaimAndSubmit(server, "business-analyst", new()
        {
            ["description"] = "Agents share one workflow.",
            ["use-cases"] = "Claim, submit.",
            ["acceptance-criteria"] = "Submit moves the item.",
        });

        var story = await Stored(Story);
        story.State.Value.ShouldBe("defined");
        story.Lease.ShouldBeNull();
        _vault.Markdown(Story).ShouldNotBeNull().ShouldContain("Agents share one workflow.");
        story.Transitions.ShouldHaveSingleItem().Role.Value.ShouldBe("business-analyst");
    }

    // TP-178: the reviewer passing the last task advances the story by rollup in the same call.
    [Fact]
    public async Task Passing_review_of_the_last_task_advances_the_story_by_rollup()
    {
        _vault.Add(Story, Notes.Typed("story", "in-progress"))
            .Add("AW-US-1-T1", Notes.Typed("task", "in-review", $"parent: \"[[{Story}]]\""))
            .Add("AW-US-1-T2", Notes.Typed("task", "done", $"parent: \"[[{Story}]]\""));
        await using var server = await Start("code-reviewer", "cr-1");

        await ClaimAndSubmit(server, "code-reviewer", new() { ["outcome"] = "clean", ["findings"] = Array.Empty<object>() });

        (await Stored("AW-US-1-T1")).State.Value.ShouldBe("done");
        var story = await Stored(Story);
        story.State.Value.ShouldBe("in-review");
        story.Transitions.ShouldHaveSingleItem().Role.Value.ShouldBe("system");
    }
}
