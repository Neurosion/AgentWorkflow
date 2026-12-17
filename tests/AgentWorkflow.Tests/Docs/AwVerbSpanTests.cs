using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// Every `aw <verb>` a shipped doc names, inline or in a fenced block, is a verb the CLI has; a verb with sub-verbs gets a sub-verb it has.
public class AwVerbSpanTests
{
    // Verb -> its sub-verbs (empty when the usage shows none). Built from CliReference.Commands and ToolVerbs, so a new verb needs no edit here.
    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlySet<string>>> Verbs = new(BuildVerbs);

    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> BuildVerbs()
    {
        var verbs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (name, usage) in CliReference.Commands)
        {
            foreach (var verb in name.Split(" / ", StringSplitOptions.TrimEntries))
            {
                verbs.TryAdd(verb, []);
            }

            foreach (var line in usage.Split('\n'))
            {
                var words = line.Replace("usage:", string.Empty, StringComparison.Ordinal).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words is not [var head, var sub, ..] || !verbs.TryGetValue(head, out var subs)) continue;
                if (IsFlag(sub) || IsPlaceholder(sub) || sub.Length == 0 || !char.IsLetter(sub[0])) continue;
                subs.Add(sub);
            }
        }

        foreach (var alias in ToolVerbs.Aliases.Keys) verbs.TryAdd(alias, []);
        verbs.TryAdd("help", []);
        return verbs.ToDictionary(p => p.Key, p => (IReadOnlySet<string>)p.Value, StringComparer.Ordinal);
    }

    /// <summary>The problem with one `aw ...` command text, or null when it checks out or is not an aw command.</summary>
    internal static string? Problem(string text, IReadOnlyDictionary<string, IReadOnlySet<string>> verbs)
    {
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens is not ["aw", var verb, ..]) return null;
        if (IsPlaceholder(verb) || IsFlag(verb)) return null;
        if (!verbs.TryGetValue(verb, out var subs)) return $"'{verb}' is not an aw verb";
        if (subs.Count == 0 || tokens.Length < 3) return null;
        var sub = tokens[2];
        if (IsFlag(sub) || IsPlaceholder(sub) || sub.Split('|').All(subs.Contains)) return null;
        return $"'{verb} {sub}': '{sub}' is not a sub-verb of {verb} ({string.Join(", ", subs.Order(StringComparer.Ordinal))})";
    }

    /// <summary>The command text of a fenced line: a leading shell prompt is dropped; null when the line is not an aw command.</summary>
    internal static string? FencedCommand(string line)
    {
        var text = line.Trim();
        foreach (var prompt in new[] { "$ ", "PS> ", "> " })
        {
            if (text.StartsWith(prompt, StringComparison.Ordinal)) { text = text[prompt.Length..].TrimStart(); break; }
        }

        return text.StartsWith("aw ", StringComparison.Ordinal) ? text : null;
    }

    /// <summary>Every line of every fenced block that is an aw command, with its 1-based line.</summary>
    internal static IEnumerable<(string File, int Line, string Text)> FencedCommands(string markdown, string file)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string? fence = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            var marker = trimmed.StartsWith("```", StringComparison.Ordinal) ? "```" : trimmed.StartsWith("~~~", StringComparison.Ordinal) ? "~~~" : null;
            if (fence is null) { if (marker is not null) fence = marker; continue; }
            if (marker == fence) { fence = null; continue; }
            var command = FencedCommand(lines[i]);
            if (command is not null) yield return (file, i + 1, command);
        }
    }

    private static bool IsFlag(string token) => token.StartsWith('-');

    private static bool IsPlaceholder(string token) =>
        token.StartsWith('<') || token.StartsWith('[') || token.StartsWith('{') || token.StartsWith('$') || token.StartsWith("...", StringComparison.Ordinal);

    private static List<string> Failures(IEnumerable<(string File, int Line, string Text)> commands) =>
    [
        .. commands
            .Select(c => (c, Problem: Problem(c.Text, Verbs.Value)))
            .Where(r => r.Problem is not null)
            .Select(r => $"{r.c.File}:{r.c.Line}: `{r.c.Text}`: {r.Problem}")
    ];

    // TC-V1
    [Fact]
    public void A_real_verb_passes_and_an_unknown_one_fails()
    {
        Problem("aw run", Verbs.Value).ShouldBeNull();
        Problem("aw notaverb", Verbs.Value).ShouldNotBeNull().ShouldContain("notaverb");
    }

    // TC-V2
    [Fact]
    public void A_tool_verb_is_a_verb()
    {
        var alias = ToolVerbs.Aliases.Keys.First();

        Problem($"aw {alias}", Verbs.Value).ShouldBeNull();
    }

    // TC-V3
    [Fact]
    public void A_verb_with_sub_verbs_takes_only_those()
    {
        Problem("aw improve intake", Verbs.Value).ShouldBeNull();
        Problem("aw improve bogus", Verbs.Value).ShouldNotBeNull();
        Problem("aw hook post-tool-use", Verbs.Value).ShouldBeNull();
        Problem("aw run some-free-argument", Verbs.Value).ShouldBeNull();
        Problem("aw improve detect|intake|verify", Verbs.Value).ShouldBeNull();
        Problem("aw improve detect|bogus", Verbs.Value).ShouldNotBeNull();
    }

    // TC-V4
    [Theory]
    [InlineData("aw <verb>")]
    [InlineData("aw <verb> x")]
    [InlineData("aw improve <x>")]
    [InlineData("aw improve [x]")]
    [InlineData("aw improve {x}")]
    [InlineData("aw improve $X")]
    [InlineData("aw improve ...")]
    public void Placeholders_are_skipped(string text) => Problem(text, Verbs.Value).ShouldBeNull();

    // TC-V5
    [Theory]
    [InlineData("aw run --x y")]
    [InlineData("aw improve -x")]
    [InlineData("aw improve --format json")]
    public void Flags_and_their_values_are_ignored(string text) => Problem(text, Verbs.Value).ShouldBeNull();

    // TC-V6
    [Theory]
    [InlineData("aw")]
    [InlineData("awk run")]
    [InlineData("aws notaverb")]
    public void Only_the_aw_prefix_is_matched(string text) => Problem(text, Verbs.Value).ShouldBeNull();

    // TC-V7
    [Fact]
    public void Fenced_aw_lines_are_checked_with_the_same_rules()
    {
        const string text = "```\n$ aw improve bogus\nPS> aw run\n> aw <verb>\nnot aw\n```\n`aw outside`\n";

        var commands = FencedCommands(text, "f.md").ToList();

        commands.ShouldBe([("f.md", 2, "aw improve bogus"), ("f.md", 3, "aw run"), ("f.md", 4, "aw <verb>")]);
        Failures(commands).Count.ShouldBe(1);
        Failures(commands)[0].ShouldContain("f.md:2");
    }

    // TC-V8: names file and line of every bad command in the shipped docs.
    [Fact]
    public void Shipped_docs_name_only_aw_verbs_that_exist()
    {
        var inline = ShippedDocs.Spans();
        var fenced = ShippedDocs.Files().SelectMany(f => FencedCommands(File.ReadAllText(Path.Combine(SourceTree.Root, f)), f));

        var failures = Failures(inline.Concat(fenced));

        failures.ShouldBeEmpty(string.Join('\n', failures));
    }
}
