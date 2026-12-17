using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// A fresh project: `aw setup` with no flags, then the server it configured runs a card from todo to done, with tokens minted by the printed hint.
public sealed class SetupKanbanE2ETests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-e2e").FullName;
    private readonly string _keys = Directory.CreateTempSubdirectory("aw-e2e-keys").FullName;
    private readonly string _bin = Directory.CreateTempSubdirectory("aw-e2e-bin").FullName;

    public void Dispose()
    {
        Directory.Delete(_dir, recursive: true);
        Directory.Delete(_keys, recursive: true);
        Directory.Delete(_bin, recursive: true);
    }

    // TC-E1
    [Fact]
    public async Task A_card_created_after_default_setup_moves_from_todo_to_done()
    {
        await using var board = await SetUpBoardAsync();

        var created = await board.CallAsync(board.Human, "create_item", new() { ["type"] = "card", ["output"] = new Dictionary<string, object?> { ["title"] = "first card" } });
        created.IsError.ShouldNotBe(true, Text(created));
        var id = Json(created).GetProperty("id").GetString()!;

        (await board.ClaimAsync(id)).ShouldBe("doing");
        (await board.StateAsync(id)).ShouldBe("doing");
        await board.SubmitAsync(id, "finish");

        (await board.StateAsync(id)).ShouldBe("done");
        id.ShouldBe("CARD-001");
    }

    // TC-E2
    [Fact]
    public async Task A_returned_card_releases_its_lease_so_a_second_claim_succeeds()
    {
        await using var board = await SetUpBoardAsync();
        var created = await board.CallAsync(board.Human, "create_item", new() { ["type"] = "card", ["output"] = new Dictionary<string, object?> { ["title"] = "again" } });
        var id = Json(created).GetProperty("id").GetString()!;
        await board.ClaimAsync(id);

        await board.SubmitAsync(id, "return");

        (await board.StateAsync(id)).ShouldBe("todo");
        (await board.ClaimAsync(id)).ShouldBe("doing");
    }

    private async Task<Board> SetUpBoardAsync()
    {
        File.WriteAllText(Path.Combine(_bin, OperatingSystem.IsWindows() ? "aw.exe" : "aw"), "");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", _keys], new EmbeddedSetupAssets(), ClientProfile.Embedded(), stdout, stderr, null, _bin, passphrase: new FixedPassphrase());
        exit.ShouldBe(0, stderr.ToString());

        var hint = stdout.ToString().Split('\n').Select(l => l.Trim()).Single(l => l.Contains("mint-token --env-file"));
        var localEnv = Path.Combine(_dir, ".agentworkflow", "local.env");
        string Mint(string role, string actor) => MintFromHint(hint, localEnv, role, actor);

        var settings = EnvFile.Read(localEnv).ToDictionary(kv => kv.Key.Replace("__", ":", StringComparison.Ordinal), kv => (string?)kv.Value);
        settings["CallLog:Enabled"] = "false";
        var server = await TestServer.StartAsync(settings, null, token: null);
        return new Board(server, Mint("human", "e2e-human"), Mint("agent", "e2e-agent"));
    }

    // The hint line as printed, with its placeholders filled and the relative env file made absolute for the test's working directory.
    private static string MintFromHint(string hint, string localEnv, string role, string actor)
    {
        var afterVerb = hint[(hint.IndexOf("mint-token ", StringComparison.Ordinal) + "mint-token ".Length)..];
        var args = afterVerb.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(a => a switch { "<role>" => role, "<name>" => actor, ".agentworkflow/local.env" => localEnv, _ => a })
            .ToArray();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = MintTokenCommand.RunAsync(() =>
        {
            var builder = MintTokenHost.CreateBuilder(args);
            builder.Services.AddSingleton<IPassphraseSource>(new FixedPassphrase());
            return builder.Build();
        }, stdout, stderr).GetAwaiter().GetResult();
        exit.ShouldBe(0, stderr.ToString());
        return stdout.ToString().Trim();
    }

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static JsonElement Json(CallToolResult result) => TestServer.Json(result);

    private sealed class Board(TestServer server, string human, string agent) : IAsyncDisposable
    {
        public string Human { get; } = human;

        public string Agent { get; } = agent;

        public async Task<CallToolResult> CallAsync(string token, string tool, Dictionary<string, object?> args)
        {
            var withToken = new Dictionary<string, object?>(args) { ["token"] = token };
            var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(withToken));
            var result = await server.Client.CallToolAsync(new CallToolRequestParams { Name = tool, Arguments = arguments }, TestContext.Current.CancellationToken);
            result.IsError.ShouldNotBe(true, Text(result));
            return result;
        }

        // Claiming a todo card starts it (todo -> doing) under the agent's lease; returns the resulting state.
        public async Task<string> ClaimAsync(string id)
        {
            var claimed = await CallAsync(Agent, "claim_next", new() { ["item"] = id });
            var json = Json(claimed);
            json.GetProperty("item").GetString().ShouldBe(id);
            return json.GetProperty("state").GetString()!;
        }

        public async Task SubmitAsync(string id, string trigger) =>
            await CallAsync(Agent, "submit", new() { ["item"] = id, ["output"] = new Dictionary<string, object?>(), ["trigger"] = trigger });

        public async Task<string> StateAsync(string id) =>
            Json(await CallAsync(Agent, "get_item", new() { ["item"] = id })).GetProperty("state").GetString()!;

        public ValueTask DisposeAsync() => server.DisposeAsync();
    }

    private sealed class FixedPassphrase : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => Outcome.Ok("e2e passphrase".ToCharArray());
    }
}
