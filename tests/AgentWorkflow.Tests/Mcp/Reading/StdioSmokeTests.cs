using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// The real executable over stdio, configured the way a client entry configures it (args + env), against a loopback fake vault.
public sealed class StdioSmokeTests : IAsyncDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "AgentWorkflow.Mcp.dll");

    private readonly FakeVault _vault = new FakeVault()
        .Add("AW-US-1", Notes.Typed("story", "backlog"))
        .Add("AW-US-2", Notes.Typed("story", "in-progress"))
        .Add("AW-US-2-T1", Notes.Typed("task", "backlog", "parent: \"[[AW-US-2]]\""));
    private readonly HttpListener _listener = new();
    private readonly Uri _baseAddress;
    private readonly Task _serving;

    public StdioSmokeTests()
    {
        _baseAddress = new Uri($"http://127.0.0.1:{FreePort()}/");
        _listener.Prefixes.Add(_baseAddress.ToString());
        _listener.Start();
        _serving = ServeAsync();
    }

    [Fact]
    public async Task Server_answers_a_read_over_stdio()
    {
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(Options()), cancellationToken: Ct);
        var token = Token("dev");

        // ListTools carries no per-call argument channel, so it lists nothing regardless of token - see
        // TokenFilters.DecodeForList and ToolSurfaceTests.Role_lists_nothing_because_list_tools_has_no_token_channel.
        (await ListToolsAsync(client, token)).ShouldBeEmpty();

        var result = await CallToolAsync(client, token, ToolNames.GetWorkItem, new Dictionary<string, object?> { ["item"] = "AW-US-1" });
        result.IsError.ShouldNotBe(true);
        TestServer.Json(result).GetProperty("type").GetString().ShouldBe("story");
    }

    [Fact]
    public async Task Claim_next_over_stdio_leases_the_ready_task_in_the_vault()
    {
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(Options()), cancellationToken: Ct);
        var token = Token("dev");

        var result = await CallToolAsync(client, token, ToolNames.ClaimNext, new Dictionary<string, object?> { ["role"] = "dev" });

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        TestServer.Json(result).GetProperty("item").GetString().ShouldBe("AW-US-2-T1");
        var stored = (await _vault.Reader().GetAsync(new("AW-US-2-T1"), Ct))!.Value;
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
            var options = Options();
            options.WorkingDirectory = planted;

            await using var client = await McpClient.CreateAsync(new StdioClientTransport(options), cancellationToken: Ct);

            // A settings file in the CWD must not stop the server itself from starting and answering calls;
            // ListTools is asserted empty everywhere now (no per-call token channel), so this checks a call instead.
            var result = await CallToolAsync(client, Token("dev"), ToolNames.GetWorkItem, new Dictionary<string, object?> { ["item"] = "AW-US-1" });
            result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        }
        finally
        {
            Directory.Delete(planted, recursive: true);
        }
    }

    // Role/actor validation moved from startup to first call (per-call RequestContext): the process starts and
    // speaks the protocol either way, but with no valid token nothing is listed and no call is answered.
    [Fact]
    public async Task Server_without_a_role_starts_but_lists_and_answers_nothing()
    {
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(Options()), cancellationToken: Ct);

        (await ListToolsAsync(client, token: null)).ShouldBeEmpty();

        var result = await CallToolAsync(client, token: null, ToolNames.GetWorkItem, new Dictionary<string, object?> { ["item"] = "AW-US-1" });

        result.IsError.ShouldBe(true);
    }

    private static string Token(string? role) => TestTokens.Mint("default", role, "dev-1");

    // ListTools has no per-call argument channel (ListToolsRequestParams carries only Cursor) - a real client
    // can't attach a token here either, so this never sends one; see TokenFilters.DecodeForList.
    private static async Task<IList<Tool>> ListToolsAsync(McpClient client, string? token) =>
        (await client.ListToolsAsync(new ListToolsRequestParams(), Ct)).Tools;

    private static Task<CallToolResult> CallToolAsync(McpClient client, string? token, string tool, Dictionary<string, object?> args) =>
        client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = tool,
                Arguments = ArgumentsWithToken(args, token),
            },
            Ct).AsTask();

    // Token rides as a normal, visible tool-call argument - no known MCP client can inject custom _meta per call.
    private static IDictionary<string, JsonElement>? ArgumentsWithToken(Dictionary<string, object?> args, string? token)
    {
        var withToken = new Dictionary<string, object?>(args);
        if (token is not null)
        {
            withToken[TokenFilters.TokenArgumentKey] = token;
        }

        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(withToken));
    }

    private StdioClientTransportOptions Options() => new()
    {
        Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
        Arguments = [ServerDll],
        WorkingDirectory = AppContext.BaseDirectory,
        EnvironmentVariables = new Dictionary<string, string?>
        {
            ["Workflows__default__Path"] = WorkflowYaml.SamplePath,
            ["Obsidian__BaseAddress"] = _baseAddress.ToString(),
            ["Obsidian__ApiKey"] = "test-key",
            ["Obsidian__NotesFolder"] = _vault.Options.NotesFolder,
            ["Session__TokenSecret"] = TestTokens.Secret,
        },
    };

    private async Task ServeAsync()
    {
        using var invoker = new HttpMessageInvoker(_vault.Handler, disposeHandler: false);
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            await RelayAsync(invoker, context);
        }
    }

    private static async Task RelayAsync(HttpMessageInvoker invoker, HttpListenerContext context)
    {
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), context.Request.Url);
        var body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
        if (body.Length > 0)
        {
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, context.Request.ContentType?.Split(';')[0] ?? "application/json");
        }

        foreach (var name in context.Request.Headers.AllKeys.OfType<string>())
        {
            request.Headers.TryAddWithoutValidation(name, context.Request.Headers[name]);
        }

        using var response = await invoker.SendAsync(request, CancellationToken.None);
        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
        var bytes = await response.Content.ReadAsByteArrayAsync();
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        _listener.Close();
        await _serving;
    }
}
