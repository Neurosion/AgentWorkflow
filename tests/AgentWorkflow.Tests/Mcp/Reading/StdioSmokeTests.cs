using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using AgentWorkflow.Tests.Integration;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// The real executable over stdio, configured the way a client entry configures it (args + env), against a loopback fake vault.
public sealed class StdioSmokeTests : IAsyncDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly LoopbackVault _vault = new(new FakeVault()
        .Add("AW-US-1", Notes.Typed("story", "backlog"))
        .Add("AW-US-2", Notes.Typed("story", "in-progress"))
        .Add("AW-US-2-T1", Notes.Typed("task", "backlog", "parent: \"[[AW-US-2]]\"")));

    private Dictionary<string, string?> Env => RealServer.ChildEnvironment(_vault, WorkflowYaml.SamplePath);

    [Fact]
    public async Task Server_answers_a_read_over_stdio()
    {
        await using var client = await RealSession.ConnectAsync(Env);
        var session = RealSession.For(client, "dev", "dev-1");

        // ListTools carries no token, so it lists every registered tool.
        (await session.ToolNamesAsync()).ShouldNotBeEmpty();

        var result = await session.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1" });
        result.IsError.ShouldNotBe(true);
        TestServer.Json(result).GetProperty("type").GetString().ShouldBe("story");
    }

    [Fact]
    public async Task Claim_next_over_stdio_leases_the_ready_task_in_the_vault()
    {
        await using var client = await RealSession.ConnectAsync(Env);

        var result = await RealSession.For(client, "dev", "dev-1").CallAsync(ToolNames.ClaimNext, new() { ["role"] = "dev" });

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        TestServer.Json(result).GetProperty("item").GetString().ShouldBe("AW-US-2-T1");
        var stored = (await _vault.Vault.Reader().GetAsync(new("AW-US-2-T1"), Ct))!.Value;
        stored.Lease!.Owner.Value.ShouldBe("dev-1");
        stored.State.Value.ShouldBe("backlog");
    }

    // A settings file planted in the client's working directory (e.g. a cloned repo) must not reconfigure the server.
    [Fact]
    public async Task Settings_file_in_the_working_directory_is_ignored()
    {
        var planted = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(planted, "appsettings.json"), """{ "Obsidian": { "CertificateThumbprint": "not-hex" } }""", Ct);
            var options = RealServer.Options(Env);
            options.WorkingDirectory = planted;

            await using var client = await McpClient.CreateAsync(new StdioClientTransport(options), cancellationToken: Ct);

            // A settings file in the CWD must not stop the server itself from starting and answering calls.
            var result = await RealSession.For(client, "dev", "dev-1").CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1" });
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
        await using var client = await RealSession.ConnectAsync(Env);

        (await client.ListToolsAsync(new ListToolsRequestParams(), Ct)).Tools.ShouldNotBeEmpty();

        var result = await client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = ToolNames.GetWorkItem,
                Arguments = new Dictionary<string, System.Text.Json.JsonElement> { ["item"] = System.Text.Json.JsonSerializer.SerializeToElement("AW-US-1") },
            },
            Ct);

        result.IsError.ShouldBe(true);
    }

    public ValueTask DisposeAsync() => _vault.DisposeAsync();
}
