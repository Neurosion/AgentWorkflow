using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using ModelContextProtocol.Client;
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
    public async Task Server_lists_role_tools_and_answers_a_read_over_stdio()
    {
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(Options("dev")), cancellationToken: Ct);

        (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name)
            .ShouldBe([.. ToolNames.Read, ToolNames.ClaimNext, ToolNames.RaiseFlag, ToolNames.AskDecision, ToolNames.Submit, ToolNames.CheckFileScope], ignoreOrder: true);

        var result = await client.CallToolAsync(ToolNames.GetWorkItem, new Dictionary<string, object?> { ["item"] = "AW-US-1" }, cancellationToken: Ct);
        result.IsError.ShouldNotBe(true);
        TestServer.Json(result).GetProperty("type").GetString().ShouldBe("story");
    }

    [Fact]
    public async Task Claim_next_over_stdio_leases_the_ready_task_in_the_vault()
    {
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(Options("dev")), cancellationToken: Ct);

        var result = await client.CallToolAsync(ToolNames.ClaimNext, new Dictionary<string, object?> { ["role"] = "dev" }, cancellationToken: Ct);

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
            var options = Options("dev");
            options.WorkingDirectory = planted;

            await using var client = await McpClient.CreateAsync(new StdioClientTransport(options), cancellationToken: Ct);

            (await client.ListToolsAsync(cancellationToken: Ct)).ShouldNotBeEmpty();
        }
        finally
        {
            Directory.Delete(planted, recursive: true);
        }
    }

    // TP-88: the process exits before speaking the protocol.
    [Fact]
    public async Task Server_without_a_role_exits_nonzero_and_writes_nothing_to_stdout()
    {
        var options = Options(null);
        var start = new ProcessStartInfo(options.Command, options.Arguments!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var (key, value) in options.EnvironmentVariables!)
        {
            start.Environment[key] = value;
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(Ct);
        var stderr = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);

        process.ExitCode.ShouldNotBe(0);
        (await stdout).ShouldBeEmpty();
        (await stderr).ShouldContain("--role");
    }

    private StdioClientTransportOptions Options(string? role) => new()
    {
        Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
        Arguments = [ServerDll, .. role is null ? Array.Empty<string>() : ["--role", role], "--actor", "dev-1"],
        WorkingDirectory = AppContext.BaseDirectory,
        EnvironmentVariables = new Dictionary<string, string?>
        {
            ["Workflow__Path"] = WorkflowYaml.SamplePath,
            ["Obsidian__BaseAddress"] = _baseAddress.ToString(),
            ["Obsidian__ApiKey"] = "test-key",
            ["Obsidian__NotesFolder"] = _vault.Options.NotesFolder,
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
