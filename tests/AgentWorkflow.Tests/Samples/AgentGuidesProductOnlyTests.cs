using System.Text.RegularExpressions;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Architecture;
using Shouldly;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Tests.Samples;

// The guides setup installs into another project hold rules that fit any workflow; this repo's own rules live under .agents/.
public sealed partial class AgentGuidesProductOnlyTests : IDisposable
{
    private static readonly string[] RepoPrivateMarkers =
        ["caveman", "ultracave", "megacave", "serena", "cavecrew", "this repo", "scripts/hooks", ".agents/", "samples/", "systematic-debugging"];

    private const string RepoRules = ".agents/repo-style.md";

    private const string RepoWorkflow = ".agents/repo-workflow.md";

    private const string RepoDefinitions = ".agents/repo-definitions.md";

    // Role and type names that are also plain English or that the guides use for every workflow.
    private static readonly string[] PlainWords = ["agent", "human", "change", "decision", "flag", "finding", "reviewer"];

    // Member names of this repo's workflow that are also keys of every tool reply or review output.
    private static readonly string[] ProductKeys = ["reason", "target"];

    private readonly string _root = Directory.CreateTempSubdirectory("aw-guides").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("docs/agents")]
    [InlineData("samples/claude-code/plugin/docs/agents")]
    public void TC_G1_the_guides_hold_no_repo_private_marker(string folder)
    {
        var guides = Directory.GetFiles(Path.Combine(SourceTree.Root, folder), "*.md");

        var found = Marked(guides);

        guides.ShouldNotBeEmpty();
        found.ShouldBeEmpty();
    }

    [Fact]
    public void TC_G1_a_seeded_marker_is_found_whatever_its_case()
    {
        var guide = Path.Combine(_root, "seeded.md");
        File.WriteAllText(guide, "- Reports: CaveMan style.\n- Navigate with SERENA.\n");

        var found = Marked([guide]);

        found.ShouldBe(["seeded.md: caveman", "seeded.md: serena"]);
    }

    [Theory]
    [InlineData("docs/agents")]
    [InlineData("samples/claude-code/plugin/docs/agents")]
    public void The_guides_name_no_role_or_item_type_of_a_sample_workflow(string folder)
    {
        var names = Workflows("*.workflow.yaml").SelectMany(w => w.Roles.Concat(w.Types)).Except(PlainWords).ToHashSet(StringComparer.Ordinal);
        var guides = Directory.GetFiles(Path.Combine(SourceTree.Root, folder), "*.md");

        var found = NamedAnywhere(guides, names);

        names.ShouldContain("architect");
        names.ShouldContain("story");
        found.ShouldBeEmpty();
    }

    // A state, move or part a setup preset also declares may be named; one only this repo's workflow declares may not.
    [Theory]
    [InlineData("docs/agents")]
    [InlineData("samples/claude-code/plugin/docs/agents")]
    public void The_guides_name_no_state_move_or_part_only_this_repos_workflow_declares(string folder)
    {
        var presets = Workflows("default.workflow.yaml").Concat(Workflows("kanban.workflow.yaml")).SelectMany(w => w.Members);
        var names = Workflows("agentworkflow*.workflow.yaml").SelectMany(w => w.Members).Except(presets).Except(ProductKeys).ToHashSet(StringComparer.Ordinal);
        var guides = Directory.GetFiles(Path.Combine(SourceTree.Root, folder), "*.md");

        var found = NamedInCode(guides, names);

        names.ShouldContain("scope-revised");
        names.ShouldContain("technical-direction");
        found.ShouldBeEmpty();
    }

    [Fact]
    public void A_seeded_workflow_name_is_found_as_a_word_and_inside_a_code_span()
    {
        var guide = Path.Combine(_root, "seeded.md");
        File.WriteAllText(guide, "- The Architect fires `submit(item, {}, \"scope-revised\")`.\n- The storyline stays.\n");

        var words = NamedAnywhere([guide], ["architect", "story"]);
        var spans = NamedInCode([guide], ["scope-revised", "revised"]);

        words.ShouldBe(["seeded.md: architect"]);
        spans.ShouldBe(["seeded.md: scope-revised"]);
    }

    [Fact]
    public void The_repo_workflow_rules_are_kept_and_the_repo_instructions_point_at_them()
    {
        var workflow = Read(RepoWorkflow);
        var definitions = Read(RepoDefinitions);
        var repoNotes = Read("AGENTS.md").Split("## Repo notes")[1];

        workflow.ShouldContain("| `architect` | story `defined`; spike `backlog` |");
        definitions.ShouldContain("**Technical direction**");
        repoNotes.ShouldContain(RepoWorkflow);
        repoNotes.ShouldContain(RepoDefinitions);
    }

    [Fact]
    public void TC_G2_the_repo_rules_file_holds_the_style_and_navigation_rules()
    {
        var rules = Read(RepoRules);

        rules.ShouldContain("caveman ultra");
        rules.ShouldContain("Serena MCP (`.serena/project.yml`");
        rules.ShouldContain("scripts/hooks/Block-TmpWrites.ps1");
    }

    [Fact]
    public void TC_G2_the_repo_instructions_point_at_the_repo_rules_file()
    {
        var claude = Read("CLAUDE.md");
        var repoNotes = Read("AGENTS.md").Split("## Repo notes")[1];

        claude.ShouldContain(RepoRules);
        repoNotes.ShouldContain(RepoRules);
    }

    [Fact]
    public void TC_G2_the_guides_setup_writes_hold_no_repo_private_marker()
    {
        var project = Path.Combine(_root, "project");
        var bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "aw.exe" : "aw"), "");
        var stderr = new StringWriter();

        var exit = SetupCommand.Run(
            ["--client", "claude", "--dir", project, "--keys-dir", Path.Combine(_root, "keys")],
            new EmbeddedSetupAssets(), ClientProfile.Embedded(), new StringWriter(), stderr, null, bin, passphrase: new FixedPassphrase());
        exit.ShouldBe(0, stderr.ToString());
        var guides = Directory.GetFiles(Path.Combine(project, ".claude", "agentworkflow", "docs", "agents"), "*.md");
        var found = Marked(guides);

        guides.Select(Path.GetFileName).Order(StringComparer.Ordinal).ShouldBe(
            Directory.GetFiles(Path.Combine(SourceTree.Root, "docs", "agents"), "*.md").Select(Path.GetFileName).Order(StringComparer.Ordinal));
        found.ShouldBeEmpty();
    }

    private static List<string> Marked(IEnumerable<string> files) =>
        files.Order(StringComparer.Ordinal)
            .SelectMany(file =>
            {
                var text = File.ReadAllText(file);
                return RepoPrivateMarkers
                    .Where(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    .Select(marker => $"{Path.GetFileName(file)}: {marker}");
            })
            .ToList();

    [GeneratedRegex("`[^`\n]+`")]
    private static partial Regex CodeSpan();

    [GeneratedRegex("[A-Za-z][A-Za-z0-9_-]*")]
    private static partial Regex Identifier();

    private static List<string> NamedAnywhere(IEnumerable<string> files, IReadOnlyCollection<string> names) =>
        Named(files, names, text => [text], StringComparer.OrdinalIgnoreCase);

    private static List<string> NamedInCode(IEnumerable<string> files, IReadOnlyCollection<string> names) =>
        Named(files, names, text => CodeSpan().Matches(text).Select(m => m.Value), StringComparer.Ordinal);

    private static List<string> Named(
        IEnumerable<string> files, IReadOnlyCollection<string> names, Func<string, IEnumerable<string>> parts, StringComparer comparer) =>
        files.Order(StringComparer.Ordinal)
            .SelectMany(file =>
            {
                var words = parts(File.ReadAllText(file)).SelectMany(part => Identifier().Matches(part).Select(m => m.Value)).ToHashSet(comparer);
                return names.Where(words.Contains).Order(StringComparer.Ordinal).Select(name => $"{Path.GetFileName(file)}: {name}");
            })
            .ToList();

    private static IEnumerable<(IReadOnlyList<string> Roles, IReadOnlyList<string> Types, IReadOnlyList<string> Members)> Workflows(string pattern) =>
        Directory.GetFiles(Path.Combine(SourceTree.Root, "samples"), pattern).Select(file =>
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(File.ReadAllText(file)));
            var root = (YamlMappingNode)yaml.Documents[0].RootNode;
            var types = Map(root, "types");
            var states = types.SelectMany(type => Map(type.Value, "states")).ToList();
            var shared = types.SelectMany(type => Sequence(type.Value, "shared"));
            var moves = states.Select(state => state.Value).Concat(shared).Append(root).SelectMany(node => Map(node, "actions"));
            IReadOnlyList<string> roles = [.. Sequence(root, "roles").Select(Name)];
            IReadOnlyList<string> typeNames = [.. types.Select(type => Name(type.Key))];
            IReadOnlyList<string> members = [.. states.Concat(moves).Concat(Map(root, "parts")).Select(entry => Name(entry.Key))];
            return (roles, typeNames, members);
        });

    private static IEnumerable<KeyValuePair<YamlNode, YamlNode>> Map(YamlNode node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var child) && child is YamlMappingNode found
            ? found.Children
            : [];

    private static IEnumerable<YamlNode> Sequence(YamlNode node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var child) && child is YamlSequenceNode found
            ? found.Children
            : [];

    private static string Name(YamlNode node) => ((YamlScalarNode)node).Value!;

    private static string Read(string path) => File.ReadAllText(Path.Combine(SourceTree.Root, path));

    private sealed class FixedPassphrase : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => Outcome.Ok("unit-test passphrase".ToCharArray());
    }
}
