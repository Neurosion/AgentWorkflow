using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Tests.Architecture;
using ModelContextProtocol.Server;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Samples;

// The agent docs name only tools the server has, and record the delivered output and dry-run behaviour.
public partial class AgentDocsToolNamesTests
{
    private static readonly string[] ScanGlobs =
    [
        "docs/agents/*.md",
        "docs/agent-block.md",
        "docs/agent-instructions.md",
        "docs/tool-reference.md",
        "samples/claude-code/plugin/docs/*.md",
        "samples/claude-code/plugin/skills/*/SKILL.md",
    ];

    // A whole backtick span holding a snake_case identifier, optionally followed by a call.
    [GeneratedRegex(@"`([a-z][a-z0-9]*(?:_[a-z0-9]+)+)(?:\([^`]*\))?`")]
    private static partial Regex Span();

    [GeneratedRegex(@"mcp__agentworkflow__([a-z][a-z0-9_]*)")]
    private static partial Regex Prefixed();

    [GeneratedRegex(@"\bno `[^`]+` tool\b", RegexOptions.IgnoreCase)]
    private static partial Regex Negation();

    internal static IEnumerable<string> Names(string line)
    {
        if (Negation().IsMatch(line))
        {
            return [];
        }

        return Span().Matches(line).Select(m => m.Groups[1].Value)
            .Concat(Prefixed().Matches(line).Select(m => m.Groups[1].Value));
    }

    private static string Path(string relative) => System.IO.Path.Combine(SourceTree.Root, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    private static string Doc(string relative) => File.ReadAllText(Path(relative));

    private static IEnumerable<string> Files(string glob)
    {
        var slash = glob.LastIndexOf('/');
        var directory = glob[..slash];
        var pattern = glob[(slash + 1)..];
        var parts = directory.Split('/');
        IEnumerable<string> directories = [Path(string.Join('/', parts.TakeWhile(p => p != "*")))];
        foreach (var rest in parts.SkipWhile(p => p != "*"))
        {
            directories = directories.SelectMany(d => Directory.EnumerateDirectories(d)).Where(_ => rest == "*");
        }

        return directories.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, pattern));
    }

    private static HashSet<string> Registered() =>
        typeof(ToolNames).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f is { IsLiteral: true } && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void Every_scanned_glob_matches_a_file() =>
        ScanGlobs.Where(g => !Files(g).Any()).ShouldBeEmpty();

    [Fact]
    public void Every_tool_named_in_a_shipped_agent_doc_exists()
    {
        var known = Registered();
        var found = new HashSet<string>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var file in ScanGlobs.SelectMany(Files).Distinct())
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (var name in Names(lines[i]))
                {
                    found.Add(name);
                    if (!known.Contains(name))
                    {
                        missing.Add($"{System.IO.Path.GetRelativePath(SourceTree.Root, file).Replace('\\', '/')}:{i + 1}:{name}");
                    }
                }
            }
        }

        found.ShouldContain("claim_next");
        found.ShouldContain("get_item");
        found.ShouldContain("get_role_tools");
        missing.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Before submitting: `workflow_state(item_id)`; more", new[] { "workflow_state" })]
    [InlineData("Loop: `claim_next(role)` then go", new[] { "claim_next" })]
    [InlineData("There is no `open_worktree` tool.", new string[0])]
    [InlineData("List with `get_role_tools` here", new[] { "get_role_tools" })]
    [InlineData("`before: [open-worktree]` and `fileScope`", new string[0])]
    [InlineData("call mcp__agentworkflow__claim_next now", new[] { "claim_next" })]
    public void The_extractor_takes_tool_spans_and_skips_negations_and_non_tools(string line, string[] expected) =>
        Names(line).ShouldBe(expected);

    [Fact]
    public void Every_registered_tool_name_is_one_McpServerTool_method()
    {
        var methods = typeof(ToolReply).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(m => m.GetCustomAttribute<ToolAttribute>()?.Name)
            .OfType<string>()
            .ToList();

        methods.Order(StringComparer.Ordinal).ShouldBe(Registered().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_tool_reference_has_the_dry_run_check_wording()
    {
        var text = Doc("docs/tool-reference.md");

        text.ShouldContain("check only: validates output against the stage's output schema and guards");
    }

    // The docs the tool ships: the CLI project's AgentDocs item, copied to the plugin by CopyDocsToPlugin.
    private static List<string> ShippedFiles()
    {
        var project = XDocument.Load(System.IO.Path.Combine(SourceTree.ProjectDir("AgentWorkflow.Cli"), "AgentWorkflow.Cli.csproj"));
        var files = project.Descendants("AgentDocs").Single().Attribute("Include")!.Value
            .Split(';')
            .Select(p => System.IO.Path.GetFileName(p.Replace('\\', '/')));

        return [.. files];
    }

    public static TheoryData<string> ShippedDocs() => [.. ShippedFiles()];

    [Theory]
    [MemberData(nameof(ShippedDocs))]
    public void The_plugin_copy_equals_the_source_doc(string file) =>
        Doc($"samples/claude-code/plugin/docs/{file}").ReplaceLineEndings().ShouldBe(Doc($"docs/{file}").ReplaceLineEndings());

    [Fact]
    public void The_shipped_doc_list_is_complete_and_every_file_exists()
    {
        var files = ShippedFiles();

        files.Count.ShouldBeGreaterThanOrEqualTo(9);
        files.ShouldContain("glossary.md");
        files.ShouldContain("build-a-workflow.md");
        files.ShouldAllBe(f => File.Exists(Path($"docs/{f}")) && File.Exists(Path($"samples/claude-code/plugin/docs/{f}")));
    }

    // Every guide the block links is shipped (AgentGuides in the csproj, embedded for setup, copied to the plugin).
    [Fact]
    public void Every_guide_in_docs_agents_is_copied_to_the_plugin_and_linked_from_the_block()
    {
        var guides = Directory.GetFiles(Path("docs/agents"), "*.md").Select(System.IO.Path.GetFileName).ToList();
        guides.ShouldNotBeEmpty();
        var block = Doc("docs/agent-block.md");
        foreach (var guide in guides)
        {
            Doc($"samples/claude-code/plugin/docs/agents/{guide}").ReplaceLineEndings().ShouldBe(Doc($"docs/agents/{guide}").ReplaceLineEndings());
            block.ShouldContain($"(docs/agents/{guide})");
        }
    }

    [Fact]
    public void The_repo_agent_index_contains_the_shipped_block() =>
        Doc("AGENTS.md").ReplaceLineEndings().ShouldContain(Doc("docs/agent-block.md").ReplaceLineEndings());
}
