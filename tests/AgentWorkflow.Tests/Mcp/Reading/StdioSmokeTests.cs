using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Integration;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Reading;

// The real executable over stdio, configured the way a client entry configures it (args + env), against a file store in a temp folder.
public sealed class StdioSmokeTests : IAsyncDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateTempSubdirectory("aw-stdio").FullName;

    private Dictionary<string, string?> Env => RealServer.ChildEnvironment(_root, Path.Combine(TestFixtures.Dir, "server-engine.yaml"));

    private async Task Seed(string id, string state)
    {
        var written = await new FileStateStore(_root).Seed(new ItemSnapshot(id, state, new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0), Ct);
        written.IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Server_answers_a_read_over_stdio()
    {
        await Seed("STORY-001", "open");
        await using var client = await RealSession.ConnectAsync(Env);
        var session = RealSession.For(client, "dev", "dev-1");

        // ListTools carries no token, so it lists every registered tool.
        (await session.ToolNamesAsync()).ShouldNotBeEmpty();

        var result = await session.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001" });
        result.IsError.ShouldNotBe(true);
        TestServer.Json(result).GetProperty("type").GetString().ShouldBe("story");
    }

    [Fact]
    public async Task Claim_next_over_stdio_leases_the_ready_story_in_the_store()
    {
        await Seed("STORY-001", "open");
        await using var client = await RealSession.ConnectAsync(Env);

        var result = await RealSession.For(client, "dev", "dev-1").CallAsync(ToolNames.ClaimNext);

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        TestServer.Json(result).GetProperty("item").GetString().ShouldBe("STORY-001");
        var stored = (await new FileStateStore(_root).Get("STORY-001", Ct))!;
        stored.Fields[LeaseFields.ClaimedBy].ShouldBe("dev-1");
        stored.State.ShouldBe("working");
    }

    // A settings file planted in the client's working directory (e.g. a cloned repo) must not reconfigure the server.
    [Fact]
    public async Task Settings_file_in_the_working_directory_is_ignored()
    {
        await Seed("STORY-001", "open");
        var planted = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(planted, "appsettings.json"), """{ "Store": { "Kind": "bogus" } }""", Ct);
            var options = RealServer.Options(Env);
            options.WorkingDirectory = planted;

            await using var client = await McpClient.CreateAsync(new StdioClientTransport(options), cancellationToken: Ct);

            // A settings file in the CWD must not stop the server itself from starting and answering calls.
            var result = await RealSession.For(client, "dev", "dev-1").CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001" });
            result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        }
        finally
        {
            Directory.Delete(planted, recursive: true);
        }
    }

    // Role/actor validation is per call: the process starts and lists tools either way, but with no valid token no call is answered.
    [Fact]
    public async Task Server_without_a_token_starts_and_lists_but_answers_no_call()
    {
        await Seed("STORY-001", "open");
        await using var client = await RealSession.ConnectAsync(Env);

        (await client.ListToolsAsync(new ListToolsRequestParams(), Ct)).Tools.ShouldNotBeEmpty();

        var result = await client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = ToolNames.GetItem,
                Arguments = new Dictionary<string, System.Text.Json.JsonElement> { ["item"] = System.Text.Json.JsonSerializer.SerializeToElement("STORY-001") },
            },
            Ct);

        result.IsError.ShouldBe(true);
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }
}
