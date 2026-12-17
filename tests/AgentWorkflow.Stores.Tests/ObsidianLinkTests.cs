using Shouldly;
namespace AgentWorkflow.Stores.Tests;

// The Obsidian store writes item references as wiki-links so the vault graph shows them; the engine only ever sees plain ids.
public sealed class ObsidianLinkTests
{
    private static ItemSnapshot Read(string yaml) => ObsidianNoteCodec.Parse("a", $"---\nstate: open\n{yaml}\n---\n", 1).Value!.Snapshot;

    [Theory]
    [InlineData("parent: \"[[US-1]]\"")]
    [InlineData("parent: \"[[US-1|Story one]]\"")]
    [InlineData("parent: \"[[US-1#Plan]]\"")]
    [InlineData("parent: US-1")]
    public void A_wiki_link_parent_reads_as_the_plain_id(string yaml) =>
        Read(yaml).Fields["parent"].ShouldBe("US-1");

    [Fact]
    public void Wiki_links_in_a_list_read_as_plain_ids() =>
        Read("depends-on:\n  - \"[[US-1-T1]]\"\n  - US-1-T2").Fields["depends-on"].ShouldBe(new List<object?> { "US-1-T1", "US-1-T2" });

    [Fact]
    public void Text_that_only_contains_a_link_is_not_changed() =>
        Read("title: \"See [[US-1]]\"").Fields["title"].ShouldBe("See [[US-1]]");

    [Fact]
    public void The_parent_is_written_as_a_wiki_link() =>
        ObsidianNoteCodec.Render("open", new Dictionary<string, object?> { ["parent"] = "US-1" }, "").Value!
            .ShouldContain("parent: \"[[US-1]]\"");

    // A field the note held as links keeps that form when written back, so editing an item never strips its graph edges.
    [Fact]
    public void A_field_read_as_links_is_written_back_as_links()
    {
        var parsed = ObsidianNoteCodec.Parse("a", "---\nstate: open\ndepends-on:\n  - \"[[US-1-T1]]\"\nowner: dev-1\n---\n", 1).Value!;

        var text = ObsidianNoteCodec.Render("open", parsed.Snapshot.Fields, parsed.Body, links: parsed.Links).Value!;

        text.ShouldContain("- \"[[US-1-T1]]\"");
        text.ShouldContain("owner: dev-1");
    }
}
