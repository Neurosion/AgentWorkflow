using System.Reflection;
using System.Text.RegularExpressions;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Definitions;
using AgentWorkflow.Core.Planning;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// A backtick span in a shipped doc that looks like a code or a name (two or more lowercase words joined by hyphens) must be one the product or a
// sample workflow really has. A name that was renamed or never existed fails with its file and line; the fix is the current name, or no backticks
// when it is prose. Fenced blocks are not read: only inline spans.
public sealed partial class KnownCodeSpanTests
{
    // Prose words docs put in backticks that no source or sample spells as a kebab-case literal.
    private static readonly string[] Allowed =
    [
        "goal-deviation", "test-gap", "security-concern", // flag categories: free-form words the sample workflows leave to the filer
        "date-time", // JSON Schema `format` name
        "too-few-criteria", "missing-criteria", // constraint codes Constraints.cs builds from the part name (`too-few-{part}`, `missing-{part}`)
    ];

    [GeneratedRegex("^[a-z]+(-[a-z]+)+$")]
    private static partial Regex Kebab();

    [GeneratedRegex("[a-z]+(?:-[a-z]+)+")]
    private static partial Regex Word();

    [GeneratedRegex("\"(?:[^\"\\\n]|\\.)*\"")]
    private static partial Regex Literal();

    private static readonly Lazy<(IReadOnlySet<string> Names, int Literals, int Sample)> Known = new(Build);

    private static IEnumerable<string> TrackedFiles(string folder, params string[] extensions)
    {
        var root = Path.Combine(SourceTree.Root, folder);
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => extensions.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));
    }

    // Wire codes: the ViolationCode and PlanCodes constants, by reflection.
    private static IEnumerable<string> ConstantCodes() =>
        new[] { typeof(ViolationCode), typeof(PlanCodes) }
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy))
            .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!);

    private static (IReadOnlySet<string> Names, int Literals, int Sample) Build()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        names.UnionWith(ConstantCodes());
        names.UnionWith(ProductYamlLoader.Vocabulary);
        names.UnionWith(CliReference.Commands.SelectMany(c => c.Name.Split(" / ")).Where(n => Kebab().IsMatch(n)));
        names.UnionWith(ToolVerbs.Aliases.Keys.Where(k => Kebab().IsMatch(k)));
        names.UnionWith(Allowed);

        // Hyphenated words inside string literals of the product source (not tests, so a fake name a test invents does not count): codes (also those built by
        // interpolation or a workflow's constraint default), tool names, verbs, built-in command names.
        var literals = TrackedFiles("src", ".cs").SelectMany(f => Literal().Matches(File.ReadAllText(f)).SelectMany(l => Word().Matches(l.Value).Select(m => m.Value))).ToList();
        names.UnionWith(literals);

        // Skill names: the folders of the three skill roots.
        foreach (var root in new[] { ".claude/skills", ".agents/skills", "samples/claude-code/plugin/skills" })
            names.UnionWith(Directory.GetDirectories(Path.Combine(SourceTree.Root, root)).Select(d => Path.GetFileName(d)!));

        // Definition vocabulary: every hyphenated word in the sample workflows, schemas and command catalog (types, states, triggers, roles, parts, links, derived names).
        var sample = TrackedFiles("samples", ".yaml", ".yml", ".json", ".example").SelectMany(f => Word().Matches(File.ReadAllText(f)).Select(m => m.Value)).ToList();
        names.UnionWith(sample);
        return (names, literals.Count, sample.Count);
    }

    /// <summary>The spans that look like a code or name and are in none of <paramref name="known"/>, with file and line.</summary>
    internal static IReadOnlyList<string> Unknown(IEnumerable<(string File, int Line, string Text)> spans, IReadOnlySet<string> known) =>
        [.. spans.Where(s => Kebab().IsMatch(s.Text) && !known.Contains(s.Text)).Select(s => $"{s.File}:{s.Line}: `{s.Text}`")];

    // TC-C1: a kebab span in none of the sets fails with file and line; single words, uppercase and spaced spans are ignored.
    [Fact]
    public void An_unrecognised_kebab_span_is_reported_and_other_spans_are_ignored()
    {
        var known = new HashSet<string> { "real-code" };
        (string, int, string)[] spans = [("a.md", 3, "real-code"), ("a.md", 4, "made-up"), ("a.md", 5, "single"), ("a.md", 6, "Upper-case"), ("a.md", 7, "two words")];

        Unknown(spans, known).ShouldBe(["a.md:4: `made-up`"]);
    }

    // TC-C2: each source admits its own word.
    [Fact]
    public void Each_recognition_source_admits_its_words()
    {
        Known.Value.Names.ShouldContain(ViolationCode.OutOfScope);
        Known.Value.Names.ShouldContain(PlanCodes.PlanPending);
        Known.Value.Names.ShouldContain("lease-claimed-by");
        Known.Value.Names.ShouldContain("write-parts");
        Known.Value.Names.ShouldContain("validate-workflow");
        Known.Value.Names.ShouldContain("resolve-plan");
        Known.Value.Names.ShouldContain("run-tests");
        Known.Value.Names.ShouldContain("max-steps");
    }

    // A name only a test invents is not product vocabulary.
    [Fact]
    public void Names_only_tests_invent_are_not_recognised()
    {
        Known.Value.Names.ShouldNotContain("not-a-token");
        Known.Value.Names.ShouldNotContain("no-such-executable");
    }

    // TC-C3: every ViolationCode constant is recognised.
    [Fact]
    public void Every_violation_code_constant_is_recognised()
    {
        var kebab = ConstantCodes().Where(c => Kebab().IsMatch(c)).ToList();

        kebab.ShouldNotBeEmpty();
        kebab.ShouldAllBe(c => Known.Value.Names.Contains(c));
    }

    // TC-C4: a source scan that finds nothing is a broken scan, not a clean one.
    [Fact]
    public void The_literal_scans_find_names()
    {
        Known.Value.Literals.ShouldBeGreaterThan(100, "the src literal scan found almost nothing: the scan is broken");
        Known.Value.Sample.ShouldBeGreaterThan(100, "the sample word scan found almost nothing: the scan is broken");
    }

    // TC-C8: the allowlist stays small and every entry is a real prose word.
    [Fact]
    public void The_allowlist_is_small()
    {
        Allowed.Length.ShouldBeLessThanOrEqualTo(20);
        Allowed.ShouldAllBe(a => Kebab().IsMatch(a));
    }

    // TC-C1, TC-C8: the shipped docs name only real codes and names.
    [Fact]
    public void Shipped_docs_name_only_known_codes_and_words()
    {
        var unknown = Unknown(ShippedDocs.Spans(), Known.Value.Names);

        unknown.ShouldBeEmpty(string.Join('\n', unknown));
    }
}
