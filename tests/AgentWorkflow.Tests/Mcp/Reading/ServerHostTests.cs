using AgentWorkflow.Mcp.Composition;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

public class ServerHostTests
{
    [Fact]
    public void Settings_file_next_to_the_binary_is_used()
    {
        // A private folder stands in for the binary's: writing into the shared test bin raced every parallel host build
        // that reads it, and a failed delete left a stale file that failed all later runs.
        var root = Directory.CreateTempSubdirectory("aw-serverhost").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "appsettings.json"), """{ "ServerHostTests": { "Probe": "binary" } }""");

            var builder = ServerHost.CreateBuilder(["--role", "dev", "--actor", "dev-1", "--Workflows:default:Path", Path.Combine(TestFixtures.Dir, "server-engine.yaml")], root);

            builder.Configuration["ServerHostTests:Probe"].ShouldBe("binary");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
