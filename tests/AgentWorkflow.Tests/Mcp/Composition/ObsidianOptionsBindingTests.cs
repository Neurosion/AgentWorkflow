using AgentWorkflow.Composition;
using AgentWorkflow.Stores.Obsidian;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Composition;

// `Store:Obsidian:*` settings become ObsidianStoreOptions; unset keys keep the options' defaults.
public sealed class ObsidianOptionsBindingTests
{
    private static readonly ObsidianStoreModule Module = new();

    private static IConfiguration Config(params (string Key, string Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))).Build();

    private static ObsidianStoreOptions Bound(IConfiguration config) => Module.OptionsFrom(StoreModules.Values(config, Module));

    [Fact]
    public void Unset_keys_keep_the_option_defaults() =>
        Bound(Config()).ShouldBe(new ObsidianStoreOptions());

    [Fact]
    public void Every_key_binds()
    {
        var options = Bound(Config(
            ("Store:Obsidian:Folder", "items"),
            ("Store:Obsidian:Command", "obs"),
            ("Store:Obsidian:Vault", "Scratch"),
            ("Store:Obsidian:ListBatchSize", "40"),
            ("Store:Obsidian:TimeoutSeconds", "90")));

        options.ShouldBe(new ObsidianStoreOptions("items", "obs", "Scratch", ListBatchSize: 40, TimeoutSeconds: 90));
    }

    [Theory]
    [InlineData("24000")]
    [InlineData("65536")]
    [InlineData("-1")]
    public void The_retired_MaxCodeLength_key_is_ignored_and_the_store_opens(string value)
    {
        Bound(Config(("Store:Obsidian:MaxCodeLength", value))).ShouldBe(new ObsidianStoreOptions());

        Should.NotThrow(() => StoreModules.Open(Config(("Store:Kind", "obsidian"), ("Store:Obsidian:MaxCodeLength", value))));
    }

    [Fact]
    public void The_old_top_level_keys_are_not_read() =>
        Bound(Config(("Obsidian:Folder", "old"), ("Obsidian:ListBatchSize", "7"))).ShouldBe(new ObsidianStoreOptions());

    [Theory]
    [InlineData("Store:Obsidian:ListBatchSize", "0")]
    [InlineData("Store:Obsidian:TimeoutSeconds", "0")]
    [InlineData("Store:Obsidian:Folder", "")]
    public void A_non_positive_or_blank_value_fails_naming_the_key(string key, string value)
    {
        var thrown = Should.Throw<OptionsValidationException>(() => StoreModules.Open(Config(("Store:Kind", "obsidian"), (key, value))));

        thrown.Failures.ShouldContain(f => f.Contains(key, StringComparison.Ordinal));
    }
}
