using System.Text.RegularExpressions;
using AgentWorkflow.Composition;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// The store settings in the docs are the declared ones: every setting has its key, env name and default, and no other store key is documented.
public class ConfigurationDocsTests
{
    private static readonly string[] Docs = ["configuration.md", "architecture.md", "dogfood-build.md"];

    private static string Read(string name) => File.ReadAllText(Path.Combine(SourceTree.Root, "docs", name));

    private static string[] Rows(string markdown) => [.. markdown.Split('\n').Where(l => l.StartsWith('|'))];

    // TC-D1
    [Fact]
    public void Every_declared_store_setting_has_a_row_with_its_key_env_name_and_default()
    {
        var rows = Rows(Read("configuration.md"));

        foreach (var module in StoreModules.All)
        {
            foreach (var setting in module.Settings)
            {
                var key = $"`{module.Section}:{setting.Name}`";
                var row = rows.SingleOrDefault(r => r.StartsWith($"| {key} |", StringComparison.Ordinal));
                row.ShouldNotBeNull($"configuration.md has no row for {key}");
                row.ShouldContain($"`{StoreModules.EnvName(module, setting.Name)}`");
                if (!string.IsNullOrEmpty(setting.Default)) row.ShouldContain(setting.Default, customMessage: $"{key} row must state its default");
                else row.ShouldMatch("(?i)unset|no default|empty", $"{key} row must say it has no default");
            }
        }
    }

    // TC-D1: a documented store key that no module declares, or the pre-module top-level key.
    [Theory]
    [InlineData("configuration.md")]
    [InlineData("architecture.md")]
    [InlineData("dogfood-build.md")]
    public void No_store_key_is_documented_that_a_module_does_not_declare(string doc)
    {
        var text = Read(doc);
        var declared = StoreModules.All.SelectMany(m => m.Settings.Select(s => $"{m.Section}:{s.Name}")).ToHashSet(StringComparer.Ordinal);
        var declaredEnv = StoreModules.All.SelectMany(m => m.Settings.Select(s => StoreModules.EnvName(m, s.Name))).ToHashSet(StringComparer.Ordinal);

        var colonKeys = Regex.Matches(text, @"\b(?:Store:)?Obsidian:[A-Z]\w*").Select(m => m.Value).Distinct();
        var envKeys = Regex.Matches(text, @"\b(?:Store__)?Obsidian__\w+").Select(m => m.Value).Distinct();

        colonKeys.Where(k => !declared.Contains(k)).ShouldBeEmpty($"{doc}: undeclared or pre-module Obsidian keys");
        envKeys.Where(k => !declaredEnv.Contains(k)).ShouldBeEmpty($"{doc}: undeclared or pre-module Obsidian env names");
    }

    // TC-D2
    [Fact]
    public void The_plugin_copy_of_the_configuration_reference_is_byte_equal()
    {
        var plugin = Path.Combine(SourceTree.Root, "samples", "claude-code", "plugin", "docs", "configuration.md");

        File.ReadAllBytes(plugin).ShouldBe(File.ReadAllBytes(Path.Combine(SourceTree.Root, "docs", "configuration.md")));
    }
}
