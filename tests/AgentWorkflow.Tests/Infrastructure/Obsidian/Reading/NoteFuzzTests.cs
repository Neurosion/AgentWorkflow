using System.Text;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

// Invariant: every mutated note reads as an item (+ violations), never an exception or a partial child.
public class NoteFuzzTests
{
    private static readonly string[] Tokens =
    [
        "---", ":", "[", "]", "{", "}", "\"", "'", "\r\n", "\n", "\t", "&a ", "*a", "!!binary ", "- ", "  - ", "**", "(", ")",
        "[[", "]]", "[[../x]]", "```", "# ", "## Tasks\n", "é", "﻿", "status:", "depends-on:", "scope: `/x`", "|", "#",
    ];

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 500)];

    private static string Mutate(string text, int seed)
    {
        var random = new Random(seed);
        var builder = new StringBuilder(text);
        for (var i = random.Next(1, 8); i > 0 && builder.Length > 0; i--)
        {
            var at = random.Next(builder.Length);
            switch (random.Next(3))
            {
                case 0:
                    builder.Remove(at, Math.Min(random.Next(1, 20), builder.Length - at));
                    break;
                case 1:
                    builder.Insert(at, Tokens[random.Next(Tokens.Length)]);
                    break;
                default:
                    builder.Length = at;
                    break;
            }
        }

        return builder.ToString();
    }

    private static NoteAssembler Assembler()
    {
        var options = new LegacyReadingOptions();
        options.TypeByIdPattern.Add(new TypeByIdPattern { Pattern = "-US-", Type = "story" });
        return new NoteAssembler(new LegacyNoteParser(options), new ObsidianReadingOptions());
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Typed_frontmatter_mutation_never_throws(int seed)
    {
        var markdown = Mutate(Notes.Full, seed);

        var family = Assembler().Assemble(new WorkItemId("AW-US-1-T2"), new ConcurrencyToken("v1"), markdown, ChildIndex.Empty);

        family.Item.Value.Id.Value.ShouldBe("AW-US-1-T2");
    }

    // Unguarded, each is an uncatchable StackOverflow in YamlDotNet that kills the process.
    public static TheoryData<string> StackBombs =>
    [
        "a: " + new string('[', 100_000),
        "a: " + string.Concat(Enumerable.Repeat("- ", 50_000)) + "x",
        "? &x [*x]\n: v",
    ];

    [Theory]
    [MemberData(nameof(StackBombs))]
    public void Stack_bomb_frontmatter_is_blocking_malformed_note(string yaml)
    {
        var family = Assembler().Assemble(new WorkItemId("AW-US-1-T2"), new ConcurrencyToken("v1"), Notes.With($"type: task\n{yaml}"), ChildIndex.Empty);

        family.Item.Store.Blocking.ShouldContain(v => v.Code == ViolationCode.MalformedNote);
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Legacy_bullet_mutation_yields_whole_children_or_unparseable(int seed)
    {
        var golden = File.ReadAllText(Path.Combine(
            SourceTree.Root, "tests", "AgentWorkflow.Tests", "Infrastructure", "Obsidian", "Legacy", "Parsing", "Golden", "AGENTWF-US-001.3a61955.md"));
        var tasks = golden.IndexOf("## Tasks", StringComparison.Ordinal);
        var markdown = golden[..tasks] + Mutate(golden[tasks..], seed);

        var family = Assembler().Assemble(new WorkItemId("AGENTWF-US-001"), new ConcurrencyToken("v1"), markdown, ChildIndex.Empty);

        family.Embedded.ShouldAllBe(c =>
            c.Value.Title.Length > 0
            && c.Value.Parent!.Value == "AGENTWF-US-001"
            && markdown.ReplaceLineEndings("\n").Contains(c.Value.Sections[new SectionName(LegacyNoteParser.DescriptionSection)], StringComparison.Ordinal));
        family.Embedded.Select(c => c.Value.Id).ShouldBeUnique();
    }
}
