using System.Text.Json.Nodes;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli;
using AgentWorkflow.Composition;
using AgentWorkflow.Core.Contracts;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// Every setting setup writes is one the product reads, and carries the product's own default where it has one.
public sealed class SetupSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("aw-settings").FullName;

    // Settings with no product default, or deliberately not the default, with the reason setup writes its own value.
    private static readonly Dictionary<string, string> SetupChoices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Store:File:Root"] = "project path; required, no default",
        ["Engine:PlanLogPath"] = "project path; the Obsidian store has no default plan log",
        ["Workflows:default:Path"] = "project path; no default",
        ["Session:PublicKeyPath"] = "generated key; no default",
        ["Commands:Path"] = "the operator's --commands path",
        ["Worktree:RepoRoot"] = "the operator's --repo-root path",
        [ToolProfiles.ProfileKey] = "the second server entry exists to be the operator one",
    };

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TC_S1_setup_names_the_cli_package_where_it_tells_the_user_to_mint()
    {
        var run = Setup(Path.Combine(_root, "project"));

        var mintLines = run.Out.Split('\n').Where(l => l.Contains("mint-token --env-file", StringComparison.Ordinal)).ToList();

        mintLines.Count.ShouldBe(1);
        mintLines[0].ShouldContain($"{SetupCommand.CliCommand} is the {SetupCommand.PackageName} package");
        mintLines[0].ShouldNotContain(McpLaunch.PackageId);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("obsidian")]
    public void TC_S2_every_written_setting_is_one_the_product_reads(string store)
    {
        var run = Setup(Path.Combine(_root, "project"), store);

        foreach (var settings in Written(run.Dir))
        {
            Should.NotThrow(() => Bind(settings));
        }
    }

    [Theory]
    [InlineData("Session:Nope")]
    [InlineData("Worktree:Nope")]
    [InlineData("Workflows:default:Nope")]
    [InlineData("Store:File:Nope")]
    [InlineData("Nope:Path")]
    public void TC_S2_a_setting_nothing_reads_fails_the_bind(string unknown)
    {
        Should.Throw<InvalidOperationException>(() => Bind(new Dictionary<string, string?> { [unknown] = "x" }));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("obsidian")]
    public void TC_S3_every_written_value_with_a_product_default_equals_it(string store)
    {
        var run = Setup(Path.Combine(_root, "project"), store);
        // A non-default store kind is the user's --store choice.
        var chosen = store == "file" ? [] : new[] { StoreModules.KindKey };
        var written = Written(run.Dir).SelectMany(s => s).Where(kv => !SetupChoices.ContainsKey(kv.Key) && !chosen.Contains(kv.Key)).Distinct().ToList();

        var expected = written.Select(kv => new KeyValuePair<string, string?>(kv.Key, ProductDefault(kv.Key))).ToList();

        written.Count.ShouldBe(store == "file" ? 1 : 2);
        written.ShouldBe(expected);
    }

    // The usage text states the default as a literal, so it needs its own pin.
    [Fact]
    public void TC_S3_the_usage_text_states_the_product_defaults()
    {
        SetupCommand.Usage.ShouldContain($"(default {ProductDefault("Store:Obsidian:Command")});");
        SetupCommand.Usage.ShouldContain($"(default \"{ProductDefault("Store:Obsidian:Folder")}\");");
    }

    [Theory]
    [InlineData("file")]
    [InlineData("obsidian")]
    public void TC_S4_a_second_run_writes_the_same_settings(string store)
    {
        var dir = Path.Combine(_root, "project");
        Setup(dir, store);
        var first = Snapshot(dir);

        Setup(dir, store);

        Snapshot(dir).ShouldBe(first);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("obsidian")]
    public void TC_S5_a_project_path_with_spaces_and_unicode_still_binds(string store)
    {
        var run = Setup(Path.Combine(_root, "my project ünï 工作"), store);

        var env = Written(run.Dir).First();

        Should.NotThrow(() => Bind(env));
        env["Workflows:default:Path"].ShouldBe(Path.Combine(run.Dir, "workflows", "default.workflow.yaml"));
    }

    private (string Dir, string Out) Setup(string dir, string store = "file")
    {
        var bin = Path.Combine(_root, "bin");
        var repo = Path.Combine(dir, "repo");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "aw.exe" : "aw"), "");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = SetupCommand.Run(
            ["--client", "claude", "--dir", dir, "--keys-dir", Path.Combine(_root, "keys"), "--store", store, "--commands", "commands.yaml", "--repo-root", repo],
            new EmbeddedSetupAssets(), ClientProfile.Embedded(), stdout, stderr, null, bin, passphrase: new FixedPassphrase());

        exit.ShouldBe(0, stderr.ToString());
        return (dir, stdout.ToString());
    }

    // The settings setup wrote: local.env, then the options each MCP entry adds after its env file.
    private static IEnumerable<Dictionary<string, string?>> Written(string dir)
    {
        var envPath = Path.Combine(dir, ".agentworkflow", "local.env");
        yield return EnvFile.Read(envPath).ToDictionary(kv => kv.Key.Replace("__", ":", StringComparison.Ordinal), kv => (string?)kv.Value);

        var servers = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, ".mcp.json")))!["mcpServers"]!.AsObject();
        foreach (var (_, entry) in servers)
        {
            entry!["env"].ShouldBeNull();
            var args = entry["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
            var extra = args.Skip(args.IndexOf("--env-file") + 2).ToArray();
            yield return new ConfigurationBuilder().AddCommandLine(extra).Build().AsEnumerable()
                .Where(kv => kv.Value is not null)
                .ToDictionary();
        }
    }

    // Throws on a key no part of the product reads. Typed sections bind strictly; the rest are matched to the product's declared keys.
    private static void Bind(IReadOnlyDictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        Strict<TokenOptions>(config.GetSection("Session"));
        Strict<WorktreeOptions>(config.GetSection("Worktree"));
        foreach (var workflow in config.GetSection("Workflows").GetChildren())
        {
            Strict<AgentWorkflow.Application.Workflows.WorkflowPathOptions>(workflow);
        }

        string[] typed = ["Session:", "Worktree:", "Workflows:"];
        string[] declared = [StoreModules.KindKey, EngineComposition.PlanLogKey, EngineComposition.CommandsKey, ToolProfiles.ProfileKey,
            .. StoreModules.All.SelectMany(m => m.Settings.Select(s => $"{m.Section}:{s.Name}"))];
        var unread = settings.Keys
            .Where(k => !typed.Any(p => k.StartsWith(p, StringComparison.OrdinalIgnoreCase)) && !declared.Contains(k, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (unread.Count > 0)
        {
            throw new InvalidOperationException($"Nothing reads: {string.Join(", ", unread)}");
        }
    }

    private static void Strict<T>(IConfigurationSection section) => section.Get<T>(o => o.ErrorOnUnknownConfiguration = true);

    // Null when the product declares no default: such a key must be listed in SetupChoices.
    private static string? ProductDefault(string key)
    {
        if (string.Equals(key, StoreModules.KindKey, StringComparison.OrdinalIgnoreCase))
        {
            return StoreModules.KindOf(new ConfigurationBuilder().Build());
        }

        return StoreModules.All
            .SelectMany(m => m.Settings.Select(s => (Key: $"{m.Section}:{s.Name}", s.Default)))
            .FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase))
            .Default;
    }

    private static Dictionary<string, string> Snapshot(string dir) =>
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(dir, f), File.ReadAllText);

    private sealed class FixedPassphrase : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => Outcome.Ok("unit-test passphrase".ToCharArray());
    }
}
