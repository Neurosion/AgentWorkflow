using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Docs;

// The three tracked skill copies (plugin, .claude, .agents) say the same thing; only the root of the doc links differs.
public sealed class SkillCopiesTests
{
    internal sealed record Root(string Path, string DocPrefix);

    internal static readonly Root[] Roots =
    [
        new("samples/claude-code/plugin/skills", "${CLAUDE_PLUGIN_ROOT}/docs/"),
        new(".claude/skills", ".claude/agentworkflow/docs/"),
        new(".agents/skills", ".agents/agentworkflow/docs/"),
    ];

    // Present only in the plugin: it installs the server into a project, which the two project-local roots do not offer.
    private static readonly string[] PluginOnly = ["setup-agentworkflow"];

    // Only SKILL.md is compared: the other files in these folders are third-party skills carried in .claude/skills alone.
    private static string Normalise(string text, Root root) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace(root.DocPrefix, "<DOCS>/", StringComparison.Ordinal);

    private static string SkillFile(Root root, string skill) => System.IO.Path.Combine(SourceTree.Root, root.Path, skill, "SKILL.md");

    // The skills that ship in the .agents root are the AgentWorkflow ones; the other roots must carry the same set.
    private static IEnumerable<string> SharedSkills() =>
        Directory.EnumerateDirectories(System.IO.Path.Combine(SourceTree.Root, Roots[2].Path)).Select(System.IO.Path.GetFileName).Select(n => n!).Order();

    public static TheoryData<string> Skills => [.. SharedSkills()];

    // TC-K1
    [Theory]
    [MemberData(nameof(Skills))]
    public void Every_root_has_each_shared_skill(string skill)
    {
        foreach (var root in Roots) File.Exists(SkillFile(root, skill)).ShouldBeTrue($"{root.Path} has no {skill}/SKILL.md");
    }

    [Fact]
    public void The_plugin_only_skills_are_the_only_extra_skills()
    {
        var pluginSkills = Directory.EnumerateDirectories(System.IO.Path.Combine(SourceTree.Root, Roots[0].Path)).Select(d => System.IO.Path.GetFileName(d)!);

        pluginSkills.Except(SharedSkills()).Order().ShouldBe(PluginOnly);
    }

    // TC-K2, TC-K3
    [Theory]
    [MemberData(nameof(Skills))]
    public void The_copies_are_identical_after_the_doc_root_and_line_endings_are_normalised(string skill)
    {
        var copies = Roots.Select(r => (r.Path, Text: Normalise(File.ReadAllText(SkillFile(r, skill)), r))).ToList();

        foreach (var copy in copies.Skip(1)) copy.Text.ShouldBe(copies[0].Text, $"{copy.Path}/{skill}/SKILL.md differs from {copies[0].Path}/{skill}/SKILL.md");
    }

    [Fact]
    public void Normalising_ignores_line_endings_and_the_doc_root_and_nothing_else()
    {
        var plugin = Roots[0];
        var local = Roots[2];

        Normalise("see `${CLAUDE_PLUGIN_ROOT}/docs/x.md`\r\nend", plugin).ShouldBe(Normalise("see `.agents/agentworkflow/docs/x.md`\nend", local));
        Normalise("a one word", plugin).ShouldNotBe(Normalise("a two word", plugin));
    }
}
