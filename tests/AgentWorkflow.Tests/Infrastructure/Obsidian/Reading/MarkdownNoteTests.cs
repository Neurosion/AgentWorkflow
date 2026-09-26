using AgentWorkflow.Infrastructure.Obsidian.Reading;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;

public class MarkdownNoteTests
{
    private static ObsidianReadingOptions Limits(int length = 1000, int depth = 4) => new() { MaxFrontmatterLength = length, MaxFrontmatterDepth = depth };

    private static void ShouldBeRejected(MarkdownNote note, string problem)
    {
        note.Frontmatter.Children.ShouldBeEmpty();
        note.Problems.ShouldHaveSingleItem().ShouldContain(problem);
    }

    [Fact]
    public void Frontmatter_over_the_length_limit_is_rejected_before_parsing() =>
        ShouldBeRejected(MarkdownNote.Parse(Notes.With("title: " + new string('x', 100)), Limits(length: 50)), "longer than 50");

    [Theory]
    [InlineData("a: [[[[x]]]]")]
    [InlineData("a: {b: {c: {d: {e: x}}}}")]
    [InlineData("a:\n  - - - - x")]
    [InlineData("a:\n  b:\n    c:\n      d:\n        e: x")]
    public void Nesting_beyond_the_depth_limit_is_rejected(string yaml) =>
        ShouldBeRejected(MarkdownNote.Parse(Notes.With(yaml), Limits(depth: 4)), "nested deeper than 4");

    [Theory]
    [InlineData("a: [[[x]]]")]
    [InlineData("a:\n  b:\n    c:\n      d: x")]
    public void Nesting_at_the_depth_limit_is_read(string yaml) =>
        MarkdownNote.Parse(Notes.With(yaml), Limits(depth: 4)).Problems.ShouldBeEmpty();

    [Theory]
    [InlineData("? [a]\n: v")]
    [InlineData("[a]: v")]
    [InlineData("{a: b}: v")]
    [InlineData("x: &k a\n*k : v")]
    [InlineData("a: {[b]: c}")]
    public void Non_scalar_or_alias_keys_are_rejected(string yaml) =>
        ShouldBeRejected(MarkdownNote.Parse(Notes.With(yaml), Limits()), "key");

    [Fact]
    public void Defaults_read_a_full_note() =>
        MarkdownNote.Parse(Notes.Full).Problems.ShouldBeEmpty();

    // Lazy text + optional closing sequence backtracks quadratically on long whitespace runs.
    [Fact(Timeout = 10_000)]
    public async Task Heading_scan_is_linear_on_long_whitespace_lines()
    {
        var line = "## " + new string(' ', 200_000) + "x" + new string('\t', 200_000) + "y";

        var note = await Task.Run(() => MarkdownNote.Parse(Notes.With("title: t", string.Join('\n', Enumerable.Repeat(line, 5)))), TestContext.Current.CancellationToken);

        note.Sections.Count.ShouldBe(5);
    }
}
