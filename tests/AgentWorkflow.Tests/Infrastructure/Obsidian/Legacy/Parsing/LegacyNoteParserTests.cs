using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Legacy.Parsing;

public class LegacyNoteParserTests
{
    private static readonly WorkItemId Parent = new("AW-US-1");

    private static LegacyNoteParser Parser(LegacyReadingOptions? options = null) => new(options ?? new LegacyReadingOptions());

    private static LegacyChildren Parse(string body) =>
        Parser().Parse(Parent, MarkdownNote.Parse($"---\ntitle: Story\nstatus: architected\n---\n{body}"));

    [Fact]
    public void Task_bullet_becomes_task_child_with_parent_title_status_deps_scope_and_whole_bullet_as_description()
    {
        const string bullet = """
            - **AW-US-1-T2**: Domain primitives. status: backlog (reopened;
              f97d6e3 reviewed clean).
              - Add `ItemTypeName`.
              - scope: `D/Primitives/**`, `D/Policy/Report.cs`,
                `T/Domain/**`.
              - depends-on: [[AW-US-1-T1]], [[AW-US-1-T0|zero]]
            """;

        var children = Parse($"## Tasks\n\n{bullet}\n");

        children.Unparseable.ShouldBeEmpty();
        var task = children.Embedded.ShouldHaveSingleItem();
        task.ShouldSatisfyAllConditions(
            t => t.Id.ShouldBe(new WorkItemId("AW-US-1-T2")),
            t => t.Type.ShouldBe(new ItemTypeName("task")),
            t => t.Parent.ShouldBe(Parent),
            t => t.Title.ShouldBe("Domain primitives"),
            t => t.State.ShouldBe(new StateName("backlog")),
            t => t.Scope.Globs.ShouldBe(["D/Primitives/**", "D/Policy/Report.cs", "T/Domain/**"]),
            t => t.Relations.ShouldBe(
                [new Relation(RelationKind.DependsOn, new WorkItemId("AW-US-1-T1")), new Relation(RelationKind.DependsOn, new WorkItemId("AW-US-1-T0"))]),
            t => t.Sections[new SectionName("Description")].ShouldBe(bullet),
            t => t.Transitions.ShouldBeEmpty());
    }

    [Fact]
    public void Inline_status_and_empty_depends_on_parse()
    {
        var task = Parse("## Tasks\n- **AW-US-1-T0**: Repo baseline. status: done. depends-on: []\n").Embedded.ShouldHaveSingleItem();

        task.Title.ShouldBe("Repo baseline");
        task.State.ShouldBe(new StateName("done"));
        task.Relations.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("- **F-7** (resolved, architect, design-gap): pass done.", "resolved", "pass done.")]
    [InlineData("- **F-12** (open, dev, design-gap, AW-US-1-T3): gap\n  continued here.\n  - nested detail", "open", "gap continued here.")]
    public void Flag_bullet_becomes_flag_child_with_suffixed_id(string bullet, string status, string title)
    {
        var children = Parse($"## Flags\n\n{bullet}\n");

        children.Unparseable.ShouldBeEmpty();
        var flag = children.Embedded.ShouldHaveSingleItem();
        flag.Id.Value.ShouldStartWith("AW-US-1-F");
        flag.Type.ShouldBe(new ItemTypeName("flag"));
        flag.Parent.ShouldBe(Parent);
        flag.State.ShouldBe(new StateName(status));
        flag.Title.ShouldBe(title);
        flag.Sections[new SectionName("Description")].ShouldBe(bullet);
    }

    [Fact]
    public void Flag_id_is_parent_suffix_number()
    {
        var options = new LegacyReadingOptions { FlagIdSuffix = "X", FlagType = "issue" };

        var flag = Parser(options).Parse(Parent, MarkdownNote.Parse("---\ntitle: t\n---\n## Flags\n- **F-09** (open, qa, gap): x\n")).Embedded.ShouldHaveSingleItem();

        flag.Id.ShouldBe(new WorkItemId("AW-US-1-X9"));
        flag.Type.ShouldBe(new ItemTypeName("issue"));
    }

    [Theory]
    [InlineData("## Tasks", "- AW-US-1-T1: no bold. status: done")]
    [InlineData("## Tasks", "- **AW-US-1-T1**: no status here")]
    [InlineData("## Tasks", "- **AW-US-1-T1**: status: done")]
    [InlineData("## Tasks", "- **OTHER-1-T1**: foreign id. status: done")]
    [InlineData("## Tasks", "- **AW-US-1-T1**: bad dep. status: done. depends-on: [[a/b]]")]
    [InlineData("## Tasks", "- **AW-US-1-T1**: bad scope. status: done\n  - scope: `/rooted/**`")]
    [InlineData("## Tasks", "- `scope:` = each task's globs")]
    [InlineData("## Flags", "- **F-1** (open, dev: missing paren")]
    [InlineData("## Flags", "- **F-1** (open): too few fields")]
    [InlineData("## Flags", "- **F-1** (open, dev, gap, task, extra): too many")]
    [InlineData("## Flags", "- F-1 (open, dev, gap): no bold")]
    [InlineData("## Flags", "- **F-99999999999** (open, dev, gap): overflow")]
    public void Unparseable_bullet_is_reported_and_other_bullets_still_parse(string heading, string bad)
    {
        var good = heading == "## Tasks" ? "- **AW-US-1-T9**: Good. status: done" : "- **F-2** (open, dev, gap): good";

        var children = Parse($"{heading}\n{bad}\n{good}\n");

        children.Embedded.ShouldHaveSingleItem();
        var violation = children.Unparseable.ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.LegacyUnparseable);
        violation.Target.ShouldBe(Parent.Value);
        violation.Message.ShouldContain(bad.Split('\n')[0]);
    }

    [Fact]
    public void Duplicate_child_id_is_unparseable_not_merged()
    {
        var children = Parse("## Tasks\n- **AW-US-1-T1**: A. status: done\n- **AW-US-1-T1**: B. status: backlog\n");

        children.Embedded.ShouldHaveSingleItem().Title.ShouldBe("A");
        children.Unparseable.ShouldHaveSingleItem();
    }

    [Fact]
    public void Link_bullets_are_links_not_children_and_mix_with_embedded_shapes()
    {
        var children = Parse("## Tasks\n- [[AW-US-1-T1]]\n- **AW-US-1-T2**: B. status: done\n\n## Flags\n- [[AW-US-1-F1|flag one]]\n");

        children.Unparseable.ShouldBeEmpty();
        children.Links.ShouldBe([new WorkItemId("AW-US-1-T1"), new WorkItemId("AW-US-1-F1")]);
        children.Embedded.ShouldHaveSingleItem().Id.ShouldBe(new WorkItemId("AW-US-1-T2"));
    }

    [Fact]
    public void Bullets_in_code_fences_and_other_sections_are_ignored()
    {
        var children = Parse("## Notes\n- **AW-US-1-T5**: X. status: done\n## Tasks\nPreamble prose.\n```\n- **AW-US-1-T6**: Y. status: done\n```\n");

        children.Embedded.ShouldBeEmpty();
        children.Unparseable.ShouldBeEmpty();
    }

    [Fact]
    public void Crlf_note_parses_like_lf()
    {
        var children = Parse("## Tasks\r\n- **AW-US-1-T1**: A. status: done\r\n  - depends-on: [[AW-US-1-T0]]\r\n");

        children.Embedded.ShouldHaveSingleItem().Relations.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("AW-US-1-T12", "AW-US-1")]
    [InlineData("AW-US-1-F3", "AW-US-1")]
    [InlineData("AW-US-1", null)]
    [InlineData("AW-US-1-T2-F3", "AW-US-1-T2")]
    [InlineData("plain", null)]
    public void Parent_of_child_id_strips_the_suffix(string child, string? parent) =>
        LegacyNoteParser.ParentOf(new WorkItemId(child)).ShouldBe(parent is null ? null : new WorkItemId(parent));

    [Fact]
    public void Type_comes_from_first_matching_pattern()
    {
        var options = new LegacyReadingOptions();
        options.TypeByIdPattern.Add(new() { Pattern = "-US-", Type = "story" });
        options.TypeByIdPattern.Add(new() { Pattern = "^AW-", Type = "other" });

        Parser(options).TypeOf(Parent).ShouldBe(new ItemTypeName("story"));
        Parser(options).TypeOf(new WorkItemId("AW-BUG-1")).ShouldBe(new ItemTypeName("other"));
        Parser(options).TypeOf(new WorkItemId("WI-1")).ShouldBeNull();
    }

    // Golden: the spec note itself before Rev 6 migration.
    [Fact]
    public void Golden_note_yields_T0_to_T17_and_every_flag()
    {
        var golden = File.ReadAllText(Path.Combine(
            SourceTree.Root, "tests", "AgentWorkflow.Tests", "Infrastructure", "Obsidian", "Legacy", "Parsing", "Golden", "AGENTWF-US-001.3a61955.md"));
        var parent = new WorkItemId("AGENTWF-US-001");

        var children = Parser().Parse(parent, MarkdownNote.Parse(golden));

        var tasks = children.Embedded.Where(c => c.Type.Value == "task").ToList();
        tasks.Select(t => t.Id.Value).ShouldBe(Enumerable.Range(0, 18).Select(n => $"AGENTWF-US-001-T{n}"));
        tasks.ShouldAllBe(t => t.Parent == parent);
        tasks.Single(t => t.Id.Value.EndsWith("-T9")).ShouldSatisfyAllConditions(
            t => t.State.ShouldBe(new StateName("backlog")),
            t => t.Relations.Select(r => r.Target.Value).ShouldBe(["AGENTWF-US-001-T6", "AGENTWF-US-001-T8"]),
            t => t.Scope.Globs.ShouldContain("I/Obsidian/Reading/**"));
        var flags = children.Embedded.Where(c => c.Type.Value == "flag").Select(f => f.Id.Value).ToList();
        flags.ShouldBe(Enumerable.Range(1, 35).Where(n => n != 4).Select(n => $"AGENTWF-US-001-F{n}"));
        // The two preamble bullets under ## Tasks are prose, not tasks: never guessed.
        children.Unparseable.Count.ShouldBe(2);
        children.Links.ShouldBeEmpty();
    }
}
