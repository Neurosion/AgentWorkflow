using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Composition;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Run;

public class RunHostServerEnvTests
{
    private static readonly string[] SecretFragments = ["ApiKey", "Secret", "Private", "Token", "Password", "Credential"];

    private static IReadOnlyDictionary<string, string> ServerEnv(Dictionary<string, string?> settings) =>
        RunHost.SessionOptions(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()).ServerEnv;

    // Session:PrivateKeyPath is left out on purpose: a secret-named key outside a forwarded section would hide the secret guard.
    private static Dictionary<string, string?> Fixture() => new()
    {
        ["Store:File:Root"] = "/dummy/store",
        ["Workflows:default:Path"] = "/dummy/workflow.yaml",
        ["Commands:Path"] = "/dummy/commands.yaml",
        ["Server:Profile"] = "agent",
        ["Obsidian:ApiKey"] = "dummy-api-key",
        ["Store:Obsidian:Token"] = "dummy-token",
        ["Run:Server:Command"] = "dummy-server",
        ["Run:Env:Allow:0"] = "DUMMY_ALLOWED",
        ["Session:PublicKeyPath"] = "/dummy/public.pem",
    };

    // Records today's behaviour.
    [Fact]
    public void Records_current_server_env_forwarded_to_the_agent_server__allowed_set_is_decided_by_PROJ_066()
    {
        var env = ServerEnv(Fixture());

        env.ShouldBe(new Dictionary<string, string>
        {
            ["Store__File__Root"] = "/dummy/store",
            ["Workflows__default__Path"] = "/dummy/workflow.yaml",
            ["Commands__Path"] = "/dummy/commands.yaml",
            ["Server__Profile"] = "agent",
            ["Session__PublicKeyPath"] = "/dummy/public.pem",
        }, ignoreOrder: true);

        // Same input, same result: no static state.
        ServerEnv(Fixture()).ShouldBe(env, ignoreOrder: true);
    }

    [Fact]
    public void Secret_named_settings_and_the_run_allowlist_are_not_forwarded()
    {
        var env = ServerEnv(Fixture());

        env.Keys.Where(k => SecretFragments.Any(s => k.Contains(s, StringComparison.OrdinalIgnoreCase))).ShouldBeEmpty();
        env.ShouldNotContainKey("Obsidian__ApiKey");
        env.ShouldNotContainKey("Store__Obsidian__Token");
        env.ShouldNotContainKey("Run__Env__Allow__0");
    }

    [Fact]
    public void Empty_values_are_not_forwarded_and_the_section_prefix_ignores_case()
    {
        ServerEnv(new() { ["Store:File:Root"] = "", ["Session:PublicKeyPath"] = "", ["Run:Server:Command"] = "dummy-server" })
            .ShouldBeEmpty();

        ServerEnv(new() { ["store:file:root"] = "/dummy/store", ["Run:Server:Command"] = "dummy-server" })
            .ShouldBe(new Dictionary<string, string> { ["store__file__root"] = "/dummy/store" }, ignoreOrder: true);
    }

    [Fact]
    public void Every_declared_store_setting_is_forwarded_and_a_legacy_Obsidian_key_is_not()
    {
        var settings = StoreModules.All
            .SelectMany(m => m.Settings.Select(x => $"{m.Section}:{x.Name}"))
            .ToDictionary(k => k, _ => (string?)"v");
        settings["Obsidian:Folder"] = "legacy";

        var env = ServerEnv(settings);

        env.Keys.Where(k => k.StartsWith("Store__", StringComparison.Ordinal)).Count().ShouldBe(settings.Count - 1);
        env.ShouldNotContainKey("Obsidian__Folder");
    }
}
