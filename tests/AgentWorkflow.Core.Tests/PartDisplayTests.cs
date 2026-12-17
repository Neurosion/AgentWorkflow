using Shouldly;
namespace AgentWorkflow.Core.Tests;

// PartDisplay/PartLine: how a part reads as text, from its JSON Schema shape alone; store-neutral.
public sealed class PartDisplayTests
{
    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static Dictionary<string, object?> Entries(params string[] props) => D(("type", "object"),
        ("required", props.Cast<object?>().ToList()), ("properties", props.ToDictionary(p => p, _ => (object?)D(("type", "string")))));

    private static PartDefinition List(string name, params (string, object?)[] extra)
    {
        var schema = D(("type", "array"), ("items", Entries("id", "text")), ("aw-key", "id"), ("aw-mint", D(("key", "id"), ("prefix", "AC"))));
        foreach (var (k, v) in extra) schema[k] = v;
        return new(name, schema);
    }

    private static PartDisplay Of(PartDefinition part) => PartDisplay.Of(part).Value!;

    private static string Refused(PartDefinition part) => PartDisplay.Of(part).Violation!.Code;

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-anything")]
    public void A_string_with_a_content_media_type_is_a_section(string mediaType)
    {
        var display = Of(new("plan", D(("type", "string"), ("contentMediaType", mediaType), ("title", "The Plan"))));

        display.Form.ShouldBe(PartForm.Section);
        display.Line.ShouldBeNull();
    }

    [Fact]
    public void A_string_without_a_content_media_type_is_inline() =>
        Of(new("title", D(("type", "string"), ("pattern", "\\S"), ("title", "Title")))).Form.ShouldBe(PartForm.Inline);

    [Fact]
    public void A_keyed_list_of_key_and_one_string_is_a_list_that_renders_one_line_per_entry()
    {
        var display = Of(List("criteria"));

        display.Form.ShouldBe(PartForm.List);
        display.Line!.Template.ShouldBe("{id}: {text}");
        display.Text(new List<object?> { D(("id", "AC1"), ("text", "a")), D(("id", "AC2"), ("text", "b")) }).ShouldBe("AC1: a\nAC2: b");
    }

    [Fact]
    public void A_keyed_list_with_a_third_property_is_inline() =>
        Of(new("c", D(("type", "array"), ("items", Entries("id", "text", "extra")), ("aw-key", "id")))).Form.ShouldBe(PartForm.Inline);

    [Fact]
    public void A_list_without_aw_key_is_inline() =>
        Of(new("c", D(("type", "array"), ("items", Entries("id", "text"))))).Form.ShouldBe(PartForm.Inline);

    [Fact]
    public void A_non_string_with_a_content_media_type_is_inline() =>
        Of(new("n", D(("type", "integer"), ("contentMediaType", "text/plain")))).Form.ShouldBe(PartForm.Inline);

    [Fact]
    public void Other_shapes_are_inline()
    {
        Of(new("estimate", D(("type", "integer")))).Form.ShouldBe(PartForm.Inline);
        Of(new("review", D(("type", "object")))).Form.ShouldBe(PartForm.Inline);
        var mixed = D(("type", "object"), ("properties", D(("id", D(("type", "string"))), ("n", D(("type", "integer"))))));
        Of(new("c", D(("type", "array"), ("items", mixed), ("aw-key", "id")))).Form.ShouldBe(PartForm.Inline);
        Of(new("c", D(("type", "array"), ("items", Entries("id", "text")), ("aw-key", "nope")))).Form.ShouldBe(PartForm.Inline);
        Of(new("c", D(("type", "array"), ("items", D(("type", "string"), ("contentMediaType", "text/plain")))))).Form.ShouldBe(PartForm.Inline);
    }

    [Fact]
    public void A_title_that_is_not_one_trimmed_line_is_unplaceable() =>
        Refused(new("n", D(("type", "string"), ("contentMediaType", "text/plain"), ("title", " padded")))).ShouldBe(PartDisplay.Unplaceable);

    [Fact]
    public void Two_text_parts_with_one_title_are_refused_naming_both()
    {
        var shared = D(("type", "string"), ("contentMediaType", "text/plain"), ("title", "Notes"));

        var refused = new PartLayout([new("a", shared), new("b", shared)]).Displays().Violation!;

        refused.Code.ShouldBe(PartDisplay.Unplaceable);
        refused.Message.ShouldBe("Parts 'a' and 'b' share the title 'Notes'; titles must be unique.");
    }

    [Fact]
    public void One_parts_title_equal_to_another_untitled_parts_name_is_refused()
    {
        var plain = D(("type", "string"), ("contentMediaType", "text/plain"));

        new PartLayout([new("notes", plain), new("b", D(("type", "string"), ("contentMediaType", "text/plain"), ("title", "notes")))])
            .Displays().Violation!.Code.ShouldBe(PartDisplay.Unplaceable);
    }

    [Fact]
    public void Inline_parts_sharing_a_title_are_not_refused()
    {
        var md = D(("type", "string"), ("contentMediaType", "text/plain"), ("title", "Notes"));

        new PartLayout([new("a", md), new("b", D(("type", "string"), ("title", "Notes")))]).Displays().IsOk.ShouldBeTrue();
    }

    [Fact]
    public void Find_resolves_a_title_before_a_part_name()
    {
        var displays = new PartLayout([new("plan", D(("type", "string"), ("contentMediaType", "text/plain"), ("title", "The Plan"))), List("criteria")]).Displays().Value!;

        PartLayout.Find(displays, "The Plan")!.Part.Name.ShouldBe("plan");
        PartLayout.Find(displays, "plan")!.Part.Name.ShouldBe("plan");
        PartLayout.Find(displays, "criteria")!.Part.Name.ShouldBe("criteria");
        PartLayout.Find(displays, "missing").ShouldBeNull();
    }

    [Fact]
    public void Line_round_trips_an_entry_with_continuation_lines()
    {
        var line = Of(List("criteria")).Line!;
        var entry = D(("id", "AC1"), ("text", "first\nsecond"));
        var text = line.Render(entry).Value!;
        text.ShouldBe("AC1: first\nsecond");
        line.Parse(text).Value!.ShouldBe(entry);
    }

    [Theory]
    [InlineData("AC1 first")]
    [InlineData("AC1: ")]
    [InlineData(": text")]
    public void Line_refuses_text_that_does_not_match(string text) =>
        Of(List("criteria")).Line!.Parse(text).Violation!.Code.ShouldBe("malformed-note");

    [Fact]
    public void Line_refuses_entries_it_could_not_read_back()
    {
        var line = Of(List("criteria")).Line!;
        line.Render(D(("id", "AC: 1"), ("text", "x"))).IsOk.ShouldBeFalse();
        line.Render(D(("id", "AC1"), ("text", " padded"))).IsOk.ShouldBeFalse();
        line.Render(D(("id", "AC1"), ("text", "x"), ("extra", "y"))).IsOk.ShouldBeFalse();
        line.Render("not an object").IsOk.ShouldBeFalse();
    }

    [Fact]
    public void Numbered_lines_mint_the_key_from_the_number()
    {
        Of(List("criteria")).Line!.Numbered("3", "x")!.ShouldBe(D(("id", "AC3"), ("text", "x")));
        Of(List("criteria")).Line!.Numbered("03", "x").ShouldBeNull();
    }

    [Fact]
    public void Text_shows_a_list_one_line_per_entry_and_other_values_as_json()
    {
        var list = Of(List("criteria"));
        list.Text(new List<object?> { D(("id", "AC1"), ("text", "a")), D(("id", "AC2"), ("text", "b")) }).ShouldBe("AC1: a\nAC2: b");
        Of(new("n", D(("type", "integer")))).Text(3L).ShouldBe("3");
        list.Text(null).ShouldBeNull();
    }
}
