using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Infrastructure.Workflows;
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
            var builder = ServerHost.CreateBuilder(["--role", "dev", "--actor", "dev-1", "--Workflows:default:Path", WorkflowYaml.SamplePath]);

            builder.Configuration["ServerHostTests:Probe"].ShouldBe("binary");
        }
        finally
        {
            File.Delete(settings);
        }
    }
}
