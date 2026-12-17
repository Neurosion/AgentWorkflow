using AgentWorkflow.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Composition;

// StoreModules picks a module by Store:Kind, derives env names from the declared settings, and reports keys no module declares.
public sealed class StoreModulesTests
{
    private static IConfiguration Config(params (string Key, string Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))).Build();

    // S1
    [Fact]
    public void An_absolute_obsidian_folder_fails_naming_the_key_and_opens_nothing()
    {
        var thrown = Should.Throw<OptionsValidationException>(() => StoreModules.Open(Config(("Store:Kind", "obsidian"), ("Store:Obsidian:Folder", "/abs"))));

        thrown.Failures.ShouldHaveSingleItem().ShouldContain("Store:Obsidian:Folder");
    }

    // S2
    [Fact]
    public void A_misspelled_setting_is_reported_once_naming_the_key()
    {
        var found = StoreModules.UnknownKeys(Config(("Store:Kind", "obsidian"), ("Store:Obsidian:Foldr", "x"), ("Store:Obsidian:Folder", "ok")));

        var warning = found.ShouldHaveSingleItem();
        warning.Target.ShouldBe("Store:Obsidian:Foldr");
        warning.Message.ShouldContain("Store:Obsidian:Foldr");
    }

    // S3
    [Fact]
    public void A_leftover_top_level_obsidian_key_is_reported_as_not_honoured()
    {
        var found = StoreModules.UnknownKeys(Config(("Obsidian:Folder", "old")));

        var warning = found.ShouldHaveSingleItem();
        warning.Message.ShouldContain("Obsidian:Folder");
        warning.Message.ShouldContain("no longer read");
        warning.Message.ShouldContain("Store:Obsidian:Folder");
    }

    [Fact]
    public void Known_keys_and_the_kind_are_not_reported() =>
        StoreModules.UnknownKeys(Config(("Store:Kind", "file"), ("Store:File:Root", "/x"), ("Store:Obsidian:Vault", "v"))).ShouldBeEmpty();

    [Fact]
    public void An_unknown_store_section_is_reported() =>
        StoreModules.UnknownKeys(Config(("Store:Sql:Server", "x"))).ShouldHaveSingleItem().Target.ShouldBe("Store:Sql");

    // S5
    [Fact]
    public void An_unknown_kind_fails_naming_the_kind_and_listing_the_known_ones()
    {
        var thrown = Should.Throw<OptionsValidationException>(() => StoreModules.Open(Config(("Store:Kind", "sql"))));

        var message = thrown.Failures.ShouldHaveSingleItem();
        message.ShouldContain("'sql'");
        foreach (var kind in StoreModules.Kinds) message.ShouldContain(kind);
    }

    // G1
    [Fact]
    public void Every_declared_setting_has_a_double_underscore_env_name()
    {
        foreach (var module in StoreModules.All)
        {
            foreach (var setting in module.Settings)
            {
                StoreModules.EnvName(module, setting.Name).ShouldBe(module.Section.Replace(":", "__") + "__" + setting.Name);
            }
        }

        StoreModules.EnvName(StoreModules.All.Single(m => m.Kind == "obsidian"), "Folder").ShouldBe("Store__Obsidian__Folder");
    }

    [Fact]
    public void Forwarded_prefixes_cover_every_module_section() =>
        StoreModules.All.ShouldAllBe(m => StoreModules.ForwardedPrefixes.Any(p => m.Section.StartsWith(p, StringComparison.Ordinal)));

    [Fact]
    public void Legacy_env_keys_are_renamed_and_the_new_key_wins()
    {
        var env = new Dictionary<string, string?>
        {
            ["Obsidian__Folder"] = "old",
            ["Obsidian:Vault"] = "v",
            ["Store__Obsidian__Folder"] = "new",
            ["Other"] = "kept",
        };

        var changes = StoreModules.MigrateLegacy(env);

        env.ShouldBe(new Dictionary<string, string?> { ["Store__Obsidian__Folder"] = "new", ["Store__Obsidian__Vault"] = "v", ["Other"] = "kept" }, ignoreOrder: true);
        changes.ShouldBe([("Obsidian__Folder", "Store__Obsidian__Folder"), ("Obsidian:Vault", "Store__Obsidian__Vault")]);
    }
}
