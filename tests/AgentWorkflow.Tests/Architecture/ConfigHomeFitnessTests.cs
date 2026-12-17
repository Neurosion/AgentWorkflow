using System.Text.RegularExpressions;
using AgentWorkflow.Composition;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// A store setting lives in its store module (AGENTWF-US-208): other source never spells a store's configuration key, so a rename or a new
// setting is one edit. Setup and StoreModules legitimately name the keys: setup writes the env file, StoreModules maps legacy names.
public sealed class ConfigHomeFitnessTests
{
    private static readonly string[] Projects =
        ["AgentWorkflow.Core", "AgentWorkflow.Stores", "AgentWorkflow.Application", "AgentWorkflow.Composition", "AgentWorkflow.Mcp", "AgentWorkflow.Cli"];

    private const string SessionFactory = "AgentWorkflow.Cli/Agents/Sessions/AgentSessionFactory.cs";

    private static readonly HashSet<string> KeyHomes = new(StringComparer.Ordinal)
    {
        "AgentWorkflow.Stores/Obsidian/ObsidianStoreModule.cs",
        "AgentWorkflow.Stores/FileSystem/FileStoreModule.cs",
        "AgentWorkflow.Composition/StoreModules.cs",
        "AgentWorkflow.Cli/SetupCommand.cs",
    };

    // A quoted literal that spells a store key in config (Store:Obsidian:Folder), env (Store__File__Root) or legacy (Obsidian__X, Obsidian:X) form.
    private static readonly Regex StoreKeyLiteral = new("""
        "[^"\r\n]*(Store(:|__)(Obsidian|File)|Obsidian(:|__))[^"\r\n]*"
        """.Trim(), RegexOptions.CultureInvariant);

    // A configuration read: an indexer, GetValue or GetSection call whose literal key names a store section.
    private static readonly Regex StoreKeyRead = new("""
        (\[|GetValue<?[A-Za-z]*>?\(|GetSection\()\s*"(Store|Obsidian)[:_]
        """.Trim(), RegexOptions.CultureInvariant);

    private static IEnumerable<(string Relative, string Text)> Sources() =>
        Projects.SelectMany(p => SourceTree.CSharpFiles(p).Select(f =>
            (Relative: p + "/" + Path.GetRelativePath(SourceTree.ProjectDir(p), f).Replace('\\', '/'), Text: File.ReadAllText(f))));

    [Fact]
    public void No_source_outside_the_store_modules_reads_a_store_key_from_configuration()
    {
        var offenders = Sources().Where(s => !KeyHomes.Contains(s.Relative) && StoreKeyRead.IsMatch(s.Text)).Select(s => s.Relative).ToList();

        offenders.ShouldBeEmpty("a store setting is read only inside its module or StoreModules: " + string.Join(", ", offenders));
    }

    [Fact]
    public void The_rules_flag_a_planted_read_and_a_planted_literal()
    {
        StoreKeyRead.IsMatch("var v = config[\"Store:Obsidian:Folder\"];").ShouldBeTrue();
        StoreKeyRead.IsMatch("config.GetValue<int>(\"Obsidian:ListBatchSize\");").ShouldBeTrue();
        StoreKeyRead.IsMatch("config[\"Session:Role\"]").ShouldBeFalse();
        StoreKeyLiteral.IsMatch("\"Obsidian__Folder\"").ShouldBeTrue();
        StoreKeyLiteral.IsMatch("\"Obsidian:ListBatchSize\"").ShouldBeTrue();
        StoreKeyLiteral.IsMatch("\"Store:Obsidian:Folder\"").ShouldBeTrue();
        StoreKeyLiteral.IsMatch("\"obsidian-command\"").ShouldBeFalse();
    }

    [Fact]
    public void No_source_outside_the_modules_and_setup_spells_a_store_key_in_a_string()
    {
        var offenders = Sources()
            .Where(s => !KeyHomes.Contains(s.Relative) && s.Relative != SessionFactory && StoreKeyLiteral.IsMatch(s.Text))
            .Select(s => s.Relative).ToList();

        offenders.ShouldBeEmpty("derive the key from the module: " + string.Join(", ", offenders));
    }

    // A declared setting that looks like a credential must be named in the agent session's forbidden env prefixes (today none is).
    [Fact]
    public void A_credential_like_store_setting_is_blocked_from_agent_sessions()
    {
        var factory = File.ReadAllText(Path.Combine(SourceTree.ProjectDir("AgentWorkflow.Cli"), "Agents", "Sessions", "AgentSessionFactory.cs"));
        var secrets = StoreModules.All
            .SelectMany(m => m.Settings
                .Where(s => Regex.IsMatch(s.Name, "Key|Token|Secret|Password|Credential", RegexOptions.IgnoreCase))
                .Select(s => StoreModules.EnvName(m, s.Name)))
            .ToList();

        foreach (var env in secrets) factory.ShouldContain($"\"{env}", customMessage: $"{env} must be in ForbiddenPrefixes");
    }
}
