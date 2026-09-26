using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

public class ServerHostTests
{
    [Fact]
    public void Settings_file_next_to_the_binary_is_used()
    {
        var settings = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        File.Exists(settings).ShouldBeFalse("the build ships no appsettings.json");

        // Moved into place whole: stdio smoke-test servers read this folder's settings concurrently.
        var staged = Path.GetTempFileName();
        File.WriteAllText(staged, """{ "ServerHostTests": { "Probe": "binary" } }""");
        File.Move(staged, settings);
        try
        {
            var builder = ServerHost.CreateBuilder([]);

            builder.Configuration["ServerHostTests:Probe"].ShouldBe("binary");
        }
        finally
        {
            File.Delete(settings);
        }
    }

    // The host starts hosted services one by one in registration order: the definition, role and actor are
    // in place (or the host has failed) before the stdio transport reads its first request.
    [Theory]
    [InlineData]
    [InlineData("--servicesStartConcurrently", "true")]
    public void Session_startup_finishes_before_the_transport_starts(params string[] extra)
    {
        using var host = ServerHost.CreateBuilder(["--role", "dev", "--actor", "dev-1", .. extra]).Build();

        host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ServicesStartConcurrently.ShouldBeFalse();
        var hosted = host.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();
        var startup = hosted.FindIndex(t => t.Name == "SessionStartup");
        var transport = hosted.FindIndex(t => t.Namespace?.StartsWith("ModelContextProtocol", StringComparison.Ordinal) == true);
        startup.ShouldBeGreaterThanOrEqualTo(0);
        transport.ShouldBeGreaterThan(startup);
    }
}
