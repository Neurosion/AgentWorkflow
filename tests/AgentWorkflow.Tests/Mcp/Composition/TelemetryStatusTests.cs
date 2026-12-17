using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AgentWorkflow.Composition;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Integration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Composition;

public sealed class TelemetryStatusTests
{
    private const string Endpoint = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private const string Protocol = "OTEL_EXPORTER_OTLP_PROTOCOL";
    private const string Headers = "OTEL_EXPORTER_OTLP_HEADERS";
    private const string OffLine = "OTLP export off: OTEL_EXPORTER_OTLP_ENDPOINT not set";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Endpoint_set_logs_one_information_line_naming_it()
    {
        var lines = await StartupLines((Endpoint, "http://collector:4317/v1"));

        lines.ShouldBe([(LogLevel.Information, "OTLP export on: endpoint http://collector:4317/v1, protocol grpc")]);
    }

    [Fact]
    public async Task Credentials_query_fragment_and_headers_never_reach_the_line()
    {
        var lines = await StartupLines(
            (Endpoint, "https://user:p%40ss@host:4318/path?token=abc#frag"),
            (Headers, "Authorization=Bearer secret"));

        lines.ShouldBe([(LogLevel.Information, "OTLP export on: endpoint https://host:4318/path, protocol grpc")]);
    }

    [Theory]
    [InlineData("http/protobuf", "http/protobuf")]
    [InlineData("grpc", "grpc")]
    [InlineData(null, "grpc")]
    public async Task Line_names_the_protocol(string? configured, string shown)
    {
        var lines = await StartupLines((Endpoint, "http://collector:4317"), (Protocol, configured));

        lines.ShouldBe([(LogLevel.Information, $"OTLP export on: endpoint http://collector:4317/, protocol {shown}")]);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("://")]
    [InlineData("user:secret")]
    public async Task Unparseable_endpoint_is_not_echoed_and_the_host_starts(string endpoint)
    {
        var lines = await StartupLines((Endpoint, endpoint));

        lines.ShouldBe([(LogLevel.Information, "OTLP export on: endpoint <unparseable>, protocol grpc")]);
    }

    [Theory]
    [InlineData("http://collector", "http://collector:80/")]
    [InlineData("https://collector/otlp", "https://collector:443/otlp")]
    public async Task Endpoint_without_a_port_shows_the_scheme_default(string endpoint, string shown)
    {
        var lines = await StartupLines((Endpoint, endpoint));

        lines.ShouldBe([(LogLevel.Information, $"OTLP export on: endpoint {shown}, protocol grpc")]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task No_endpoint_logs_the_off_line(string? endpoint)
    {
        var lines = await StartupLines((Endpoint, endpoint));

        lines.ShouldBe([(LogLevel.Information, OffLine)]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://collector:4317")]
    public async Task Starting_the_hosted_service_again_logs_nothing_more(string? endpoint)
    {
        var log = new Capture();
        using var host = Build(log, (Endpoint, endpoint));
        await host.StartAsync(Ct);
        var status = host.Services.GetServices<IHostedService>().OfType<TelemetryStatus>().ShouldHaveSingleItem();

        await status.StartAsync(Ct);

        log.Lines.Count.ShouldBe(1);
        await host.StopAsync(Ct);
    }

    [Fact]
    public void Status_source_does_not_name_the_headers_setting()
    {
        var source = File.ReadAllText(Path.Combine(SourceTree.ProjectDir("AgentWorkflow.Composition"), "TelemetryStatus.cs"));

        source.ShouldNotContain(Headers);
        source.ShouldNotContain("HEADERS", Case.Insensitive);
    }

    [Theory]
    [InlineData("http://127.0.0.1:1", "OTLP export on: endpoint http://127.0.0.1:1/, protocol grpc")]
    [InlineData(null, OffLine)]
    public async Task Server_process_writes_the_line_to_stderr_and_keeps_stdout_for_mcp(string? endpoint, string expected)
    {
        var store = Directory.CreateTempSubdirectory("aw-status").FullName;
        try
        {
            var (stdout, stderr) = await RunServer(store, endpoint);

            stderr.Count(l => l.Trim() == expected).ShouldBe(1, string.Join('\n', stderr));
            stdout.ShouldNotBeEmpty();
            stdout.ShouldAllBe(l => JsonDocument.Parse(l, default).RootElement.GetProperty("jsonrpc").GetString() == "2.0");
        }
        finally
        {
            Directory.Delete(store, recursive: true);
        }
    }

    private static async Task<(IReadOnlyList<string> Stdout, IReadOnlyList<string> Stderr)> RunServer(string store, string? endpoint)
    {
        var options = RealServer.Options(RealServer.ChildEnvironment(store, Path.Combine(TestFixtures.Dir, "server-engine.yaml")));
        var start = new ProcessStartInfo(options.Command)
        {
            WorkingDirectory = options.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in options.Arguments!)
        {
            start.ArgumentList.Add(argument);
        }

        // The test runner's own telemetry settings must not decide the outcome.
        foreach (var inherited in start.Environment.Keys.Where(k => k.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(inherited);
        }

        foreach (var (key, value) in options.EnvironmentVariables!)
        {
            start.Environment[key] = value;
        }

        start.Environment["Telemetry__SnapshotSeconds"] = "0";
        if (endpoint is not null)
        {
            start.Environment[Endpoint] = endpoint;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var server = Process.Start(start)!;
        try
        {
            var errors = server.StandardError.ReadToEndAsync(deadline.Token);
            await server.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""");
            await server.StandardInput.FlushAsync(deadline.Token);
            var first = await server.StandardOutput.ReadLineAsync(deadline.Token);
            server.StandardInput.Close();
            var rest = await server.StandardOutput.ReadToEndAsync(deadline.Token);
            await server.WaitForExitAsync(deadline.Token);

            return ([.. Lines(first + "\n" + rest)], [.. Lines(await errors)]);
        }
        finally
        {
            if (!server.HasExited)
            {
                server.Kill(entireProcessTree: true);
            }
        }
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static async Task<IReadOnlyList<(LogLevel, string)>> StartupLines(params (string Key, string? Value)[] settings)
    {
        var log = new Capture();
        using var host = Build(log, settings);

        await host.StartAsync(Ct);
        await host.StopAsync(Ct);

        return [.. log.Lines];
    }

    // The production registration on a host that sees only the given settings.
    private static IHost Build(Capture log, params (string Key, string? Value)[] settings)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        // No collector listens: a short export timeout keeps shutdown quick.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Telemetry:SnapshotSeconds"] = "0", ["OTEL_EXPORTER_OTLP_TIMEOUT"] = "100" });
        builder.Configuration.AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Key, s.Value)));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Logging.AddProvider(log);
        builder.Services.AddAgentWorkflowTelemetry(builder.Configuration);
        return builder.Build();
    }

    // Keeps what TelemetryStatus logs; other categories are the host's and the exporter's.
    private sealed class Capture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(LogLevel, string)> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(TelemetryStatus).FullName ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue((logLevel, formatter(state, exception)));

        public void Dispose()
        {
        }
    }
}
