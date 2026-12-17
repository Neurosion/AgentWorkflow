using Shouldly;
using static AgentWorkflow.Stores.Tests.TestParts;
namespace AgentWorkflow.Stores.Tests;

// Section parts in the note body: `## <heading>` per part, preamble and unknown sections kept.
public sealed class ObsidianBodyCodecTests
{
    private static readonly ObsidianLayout Layout = Notes;

    private static ObsidianNoteCodec.Parsed Parse(string text) => ObsidianNoteCodec.Parse("a", text, 1, Layout).Value!;

    private static string Render(IReadOnlyDictionary<string, object?> fields, string body) => ObsidianNoteCodec.Render("todo", fields, body, Layout).Value!;

    [Fact]
    public void Section_parts_render_into_the_body_and_read_back()
    {
        var text = Render(D(("plan", "do it\nthen test"), ("notes", "hi")), "intro\n");
        text.ShouldBe("---\nstate: todo\n---\nintro\n## Plan\n\ndo it\nthen test\n\n## Notes\n\nhi\n\n");
        var parsed = Parse(text);
        parsed.Snapshot.Fields["plan"].ShouldBe("do it\nthen test");
        parsed.Snapshot.Fields["notes"].ShouldBe("hi");
        parsed.Body.ShouldStartWith("intro\n");
    }

    [Fact]
    public void Section_parts_are_not_written_to_frontmatter()
    {
        var text = Render(D(("plan", "x"), ("other", "y")), "");
        var front = text.Split("---\n")[1];
        front.ShouldNotContain("plan");
        front.ShouldContain("other: \"y\"");
    }

    [Fact]
    public void Unchanged_parts_keep_a_hand_edited_body_byte_for_byte()
    {
        const string body = "free text\r\n\r\n## Plan\r\nstep 1\r\n\r\n\r\n## Done\r\nyes\r\n";
        var note = "---\nstate: todo\n---\n" + body;
        var parsed = Parse(note);
        parsed.Snapshot.Fields["plan"].ShouldBe("step 1");
        parsed.Snapshot.Fields["done"].ShouldBe("yes");
        Render(parsed.Snapshot.Fields, parsed.Body).ShouldBe(note);
    }

    [Fact]
    public void Changed_part_keeps_the_preamble_and_other_sections()
    {
        var parsed = Parse("---\nstate: todo\n---\nfree text\n## Plan\n\nold\n\n## Mine\n\nkeep\n");
        var fields = parsed.Snapshot.Fields.ToDictionary(f => f.Key, f => f.Value);
        fields["plan"] = "new";
        Render(fields, parsed.Body).ShouldBe("---\nstate: todo\n---\nfree text\n## Plan\n\nnew\n\n## Mine\n\nkeep\n\n");
    }

    [Fact]
    public void Absent_part_drops_its_section_but_keeps_the_preamble()
    {
        var parsed = Parse("---\nstate: todo\n---\nfree\n## Plan\n\nx\n");
        Render(D(), parsed.Body).ShouldBe("---\nstate: todo\n---\nfree\n");
    }

    [Fact]
    public void Blank_section_reads_as_absent() =>
        Parse("---\nstate: todo\n---\n## Plan\n\n\n").Snapshot.Fields.ShouldNotContainKey("plan");

    [Fact]
    public void Section_text_that_would_split_into_a_new_section_is_a_violation()
    {
        string Code(object? text) => ObsidianNoteCodec.Render("todo", D(("plan", text)), "", Layout).Violation?.Code ?? "ok";
        Code("ok\n## sneaky\nmore").ShouldBe("invalid-value");
        Code("### deeper is fine").ShouldBe("ok");
        Code(new List<object?> { "x" }).ShouldBe("invalid-value");
    }

    [Fact]
    public void No_layout_keeps_every_field_in_the_frontmatter_and_the_body_untouched()
    {
        var text = ObsidianNoteCodec.Render("todo", D(("plan", "x")), "## Plan\n\nhand\n").Value!;
        text.ShouldBe("---\nstate: todo\nplan: x\n---\n## Plan\n\nhand\n");
        ObsidianNoteCodec.Parse("a", text, 1).Value!.Snapshot.Fields["plan"].ShouldBe("x");
    }
}
