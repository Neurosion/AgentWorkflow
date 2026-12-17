using AgentWorkflow.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Composition;

// OTLP export turns on when OTEL_EXPORTER_OTLP_ENDPOINT is set in the --env-file or the process environment.
// Precedence (HostBuilders.AddEnvFile): env-file beats process env.
[Collection(EnvFileCollection.Name)]
public sealed class TelemetryCompositionTests : IDisposable
{
    private const string Endpoint = "OTEL_EXPORTER_OTLP_ENDPOINT";
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-otel").FullName;
    private readonly string? _saved = Environment.GetEnvironmentVariable(Endpoint);

    public TelemetryCompositionTests() => Environment.SetEnvironmentVariable(Endpoint, null);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Endpoint, _saved);
        Directory.Delete(_dir, recursive: true);
    }

    private string EnvFileWith(params string[] lines)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".env");
        File.WriteAllLines(path, lines);
        return path;
    }

    private static ServiceProvider Compose(string[] args, out bool registered)
    {
        IConfiguration config = HostBuilders.Create(args).Configuration;
        var services = new ServiceCollection();
        services.AddSingleton(config);
        services.AddAgentWorkflowTelemetry(config);
        var provider = services.BuildServiceProvider();
        registered = provider.GetService<MeterProvider>() is not null;
        return provider;
    }

    private static Uri? ExporterEndpoint(ServiceProvider provider) =>
        provider.GetRequiredService<IOptionsMonitor<OtlpExporterOptions>>().Get(Options.DefaultName).Endpoint;

    [Fact]
    public void Env_file_endpoint_registers_the_exporter()
    {
        var file = EnvFileWith("OTEL_EXPORTER_OTLP_ENDPOINT=http://envfile.example:4317");

        using var provider = Compose(["--env-file", file], out var registered);

        registered.ShouldBeTrue();
        ExporterEndpoint(provider).ShouldBe(new Uri("http://envfile.example:4317"));
    }

    [Fact]
    public void Process_env_endpoint_registers_the_exporter()
    {
        Environment.SetEnvironmentVariable(Endpoint, "http://env.example:4317");

        using var provider = Compose([], out var registered);

        registered.ShouldBeTrue();
        ExporterEndpoint(provider).ShouldBe(new Uri("http://env.example:4317"));
    }

    [Fact]
    public void No_source_registers_nothing_and_does_not_throw()
    {
        using var provider = Compose([], out var registered);

        registered.ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_endpoint_in_either_source_counts_as_unset(string blank)
    {
        var file = EnvFileWith($"OTEL_EXPORTER_OTLP_ENDPOINT={blank}");
        using var fromFile = Compose(["--env-file", file], out var fileRegistered);
        Environment.SetEnvironmentVariable(Endpoint, blank);
        using var fromEnv = Compose([], out var envRegistered);

        (fileRegistered, envRegistered).ShouldBe((false, false));
    }

    [Fact]
    public void Env_file_wins_over_process_env()
    {
        Environment.SetEnvironmentVariable(Endpoint, "http://env.example:4317");
        var file = EnvFileWith("OTEL_EXPORTER_OTLP_ENDPOINT=http://envfile.example:4317");

        using var provider = Compose(["--env-file", file], out _);

        ExporterEndpoint(provider).ShouldBe(new Uri("http://envfile.example:4317"));
    }

    [Fact]
    public void Env_file_with_quotes_comments_and_blank_lines_is_read()
    {
        var file = EnvFileWith("# c", "", "Other=1", "OTEL_EXPORTER_OTLP_ENDPOINT=\"http://quoted.example:4317\"");

        using var provider = Compose(["--env-file", file], out var registered);

        registered.ShouldBeTrue();
        ExporterEndpoint(provider).ShouldBe(new Uri("http://quoted.example:4317"));
    }
}
