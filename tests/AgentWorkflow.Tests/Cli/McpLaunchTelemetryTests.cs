using System.IO.Pipelines;
using System.Text.Json.Nodes;
using AgentWorkflow.Cli;
using AgentWorkflow.Composition;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Mcp.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using OpenTelemetry.Metrics;
using Shouldly;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Cli;

// The server started the way setup's client entry starts it turns OTLP export on from the env file that entry names.
// Runs with the env-file tests: both depend on the process's environment variables.
[Collection(EnvFileCollection.Name)]
public sealed class McpLaunchTelemetryTests : IDisposable
{
    private const string Endpoint = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string OnLine = "OTLP export on: endpoint http://127.0.0.1:1/, protocol grpc";
    private const string OffLine = "OTLP export off: OTEL_EXPORTER_OTLP_ENDPOINT not set";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-launch").FullName;
    private readonly string _keys = Directory.CreateTempSubdirectory("aw-launch-keys").FullName;
    private readonly string _bin = Directory.CreateTempSubdirectory("aw-launch-bin").FullName;
    private readonly Dictionary<string, string?> _environment = [];

    public McpLaunchTelemetryTests()
    {
        File.WriteAllText(Path.Combine(_bin, OperatingSystem.IsWindows() ? "aw.exe" : "aw"), "");
        // The test runner's own telemetry settings must not decide the outcome.
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            SetEnvironment(name, null);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _environment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        Directory.Delete(_dir, recursive: true);
        Directory.Delete(_keys, recursive: true);
        Directory.Delete(_bin, recursive: true);
    }

    [Fact]
    public async Task Endpoint_in_the_entrys_env_file_turns_export_on()
    {
        var (args, envFile) = SetupEntry();
        File.AppendAllLines(envFile, [$"{Endpoint}=http://127.0.0.1:1"]);

        var (exporting, lines) = await Start(args);

        exporting.ShouldBeTrue();
        lines.ShouldBe([OnLine]);
    }

    [Fact]
    public async Task Env_file_without_an_endpoint_leaves_export_off()
    {
        var (args, _) = SetupEntry();

        var (exporting, lines) = await Start(args);

        exporting.ShouldBeFalse();
        lines.ShouldBe([OffLine]);
    }

    [Fact]
    public async Task Endpoint_in_the_process_environment_turns_export_on_without_an_env_file()
    {
        var (_, envFile) = SetupEntry();
        foreach (var (key, value) in EnvFile.Read(envFile))
        {
            SetEnvironment(key, value);
        }

        SetEnvironment(Endpoint, "http://127.0.0.1:1");

        var (exporting, lines) = await Start([]);

        exporting.ShouldBeTrue();
        lines.ShouldBe([OnLine]);
    }

    private void SetEnvironment(string name, string? value)
    {
        _environment.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    // Runs setup and returns what its client entry passes the server (everything after dnx's `--`), with the env file it names.
    private (string[] Args, string EnvFile) SetupEntry()
    {
        var stderr = new StringWriter();
        var exit = SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", _keys], new EmbeddedSetupAssets(), ClientProfile.Embedded(), new StringWriter(), stderr, null, _bin, passphrase: new FixedPassphrase());
        exit.ShouldBe(0, stderr.ToString());

        var entry = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, ".mcp.json")))!["mcpServers"]!["workflow"]!;
        var written = entry["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray();
        var launch = McpLaunch.Dnx();
        entry["command"]!.GetValue<string>().ShouldBe(launch.Command);
        written.Take(launch.Args.Count + 1).ShouldBe([.. launch.Args, "--"]);
        var args = written[(launch.Args.Count + 1)..];
        var envFile = Path.Combine(_dir, ".agentworkflow", "local.env");
        args.ShouldBe(["--env-file", envFile]);
        // No collector listens: a short export timeout keeps shutdown quick.
        File.AppendAllLines(envFile, ["Telemetry__SnapshotSeconds=0", "OTEL_EXPORTER_OTLP_TIMEOUT=100"]);

        return (args, envFile);
    }

    // The server's own host builder; only the transport is swapped, so the test process's stdin and stdout are left alone.
    private static async Task<(bool Exporting, IReadOnlyList<string> Lines)> Start(string[] args)
    {
        var builder = ServerHost.CreateBuilder(args);
        builder.Logging.AddFakeLogging();
        builder.Services.AddMcpServer().WithStreamServerTransport(new Pipe().Reader.AsStream(), new Pipe().Writer.AsStream());
        using var host = builder.Build();
        await host.StartAsync(Ct);
        var exporting = host.Services.GetService<MeterProvider>() is not null;
        var lines = host.Services.GetFakeLogCollector().GetSnapshot()
            .Where(r => r.Category == typeof(TelemetryStatus).FullName)
            .Select(r => r.Message)
            .ToList();
        await host.StopAsync(Ct);

        return (exporting, lines);
    }

    private sealed class FixedPassphrase : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => Outcome.Ok("unit-test passphrase".ToCharArray());
    }
}
