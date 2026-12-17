using System.Text.Json;
using AgentWorkflow.Composition;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp;

// server.json lists the store environment variables; they follow the declared settings, so a rename or a new setting cannot leave it stale.
public class ServerJsonSettingsTests
{
    private static string[] EnvNames()
    {
        var path = Path.Combine(SourceTree.Root, "src", "AgentWorkflow.Mcp", ".mcp", "server.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return [.. doc.RootElement.GetProperty("packages")[0].GetProperty("environmentVariables").EnumerateArray().Select(e => e.GetProperty("name").GetString()!)];
    }

    [Fact]
    public void Every_declared_store_setting_has_a_server_json_entry_with_its_env_name()
    {
        var declared = StoreModules.All.SelectMany(m => m.Settings.Select(s => StoreModules.EnvName(m, s.Name))).ToList();

        declared.Except(EnvNames()).ShouldBeEmpty();
    }

    [Fact]
    public void No_store_entry_is_left_without_a_declared_setting()
    {
        var declared = StoreModules.All.SelectMany(m => m.Settings.Select(s => StoreModules.EnvName(m, s.Name))).ToHashSet(StringComparer.Ordinal);

        var stale = EnvNames().Where(n => n.StartsWith("Store__", StringComparison.Ordinal) && n != "Store__Kind" && !declared.Contains(n));

        stale.ShouldBeEmpty();
        EnvNames().ShouldNotContain(n => n.StartsWith("Obsidian__", StringComparison.Ordinal));
    }
}
