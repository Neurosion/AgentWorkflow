using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Mcp.Reading;
using Shouldly;

namespace AgentWorkflow.Tests.ObjectPart;

// Characterization of one capped object part on a scratch store (AGENTWF-US-204). Each test owns a temp store root.
public class ObjectPartSubmitTests
{
    internal const string ItemId = "STORY-001";
    internal const string Actor = "dev-1";

    internal static string WorkflowPath => Path.Combine(TestFixtures.Dir, "object-part", "workflow.yaml");

    internal static async Task<TestServer> StartAsync(string? state = "drafting")
    {
        var config = TestServer.Config(WorkflowPath);
        var server = await TestServer.StartAsync(config, replace: null, token: TestTokens.Mint("default", "dev", Actor));
        if (state is not null)
        {
            await server.SeedAsync(ItemId, state, "story", fields: new Dictionary<string, object?>
            {
                ["title"] = "Object part",
                [LeaseFields.ClaimedBy] = Actor,
                [LeaseFields.Expires] = "2099-01-01T00:00:00Z",
            });
        }

        return server;
    }

    internal static JsonObject Design(string approach = "Use one object part", string flow = "Submit, then read")
    {
        var result = new JsonObject
        {
            ["approach"] = approach,
            ["flow"] = flow,
            ["contracts"] = new JsonArray("IFoo.Bar"),
            ["risks"] = new JsonArray("display unknown", "caps drift"),
            ["reuses"] = new JsonArray(new JsonObject { ["path"] = "src/A.cs", ["symbol"] = "A.B", ["how"] = "call it" }),
            ["rejected"] = new JsonArray("flat parts"),
        };
        return result;
    }

    internal static Task<ModelContextProtocol.Protocol.CallToolResult> SubmitAsync(TestServer server, string trigger, JsonObject design)
    {
        var args = new Dictionary<string, object?>
        {
            ["item"] = ItemId,
            ["trigger"] = trigger,
            ["output"] = new JsonObject { ["design"] = design },
        };
        return server.CallAsync(ToolNames.Submit, args);
    }

    internal static async Task<JsonElement> StoredDesignAsync(TestServer server)
    {
        var item = await server.CallAsync(ToolNames.GetItem, new() { ["item"] = ItemId });
        item.IsError.ShouldNotBe(true, TestServer.Json(item).ToString());
        var result = TestServer.Json(item).GetProperty("parts").GetProperty("design");
        return result;
    }

    [Fact]
    public async Task Accepted_submit_stores_every_subfield()
    {
        await using var server = await StartAsync();
        var design = Design();

        var submitted = await SubmitAsync(server, "drafted", design);

        submitted.IsError.ShouldNotBe(true, TestServer.Json(submitted).ToString());
        var stored = await StoredDesignAsync(server);
        JsonNode.Parse(stored.GetRawText())!.ToJsonString().ShouldBe(design.ToJsonString());
    }

    [Fact]
    public async Task Scratch_root_is_under_temp()
    {
        var config = TestServer.Config(WorkflowPath);

        var root = Path.GetFullPath(config["Store:File:Root"]!);

        root.ShouldStartWith(Path.GetFullPath(Path.GetTempPath()));
    }

    [Fact]
    public async Task Resubmit_replaces_not_merges()
    {
        await using var server = await StartAsync();
        (await SubmitAsync(server, "drafted", Design("First approach", "First flow"))).IsError.ShouldNotBe(true);
        var second = Design("Second approach", "Second flow");
        second["risks"] = new JsonArray("only risk");

        var amended = await SubmitAsync(server, "design-amend", second);

        amended.IsError.ShouldNotBe(true, TestServer.Json(amended).ToString());
        var stored = (await StoredDesignAsync(server)).GetRawText();
        JsonNode.Parse(stored)!.ToJsonString().ShouldBe(second.ToJsonString());
        stored.ShouldNotContain("First");
        stored.ShouldNotContain("display unknown");
    }

    [Fact]
    public async Task Resubmit_omitting_an_optional_list_clears_it()
    {
        await using var server = await StartAsync();
        (await SubmitAsync(server, "drafted", Design())).IsError.ShouldNotBe(true);
        var second = Design();
        second.Remove("risks");

        var amended = await SubmitAsync(server, "design-amend", second);

        amended.IsError.ShouldNotBe(true, TestServer.Json(amended).ToString());
        var stored = await StoredDesignAsync(server);
        stored.TryGetProperty("risks", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Exact_caps_are_accepted()
    {
        await using var server = await StartAsync();
        var design = Design(new string('a', 40), new string('f', 60));
        design["contracts"] = new JsonArray("a", "b", "c");

        var submitted = await SubmitAsync(server, "drafted", design);

        submitted.IsError.ShouldNotBe(true, TestServer.Json(submitted).ToString());
        JsonNode.Parse((await StoredDesignAsync(server)).GetRawText())!.ToJsonString().ShouldBe(design.ToJsonString());
    }
}
