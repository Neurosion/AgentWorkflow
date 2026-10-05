using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Policy;

// TC20, TC22, TC24
public class TextMarkersTests
{
    private static WorkItemId Resolve(string key) => new($"AW-1-{key.ToUpperInvariant()}9");

    [Fact]
    public void Expand_replaces_each_marker_including_repeats_and_neighbours() =>
        TextMarkers.Expand("see {@a}, {@b} and {@a}.{@a}", Resolve).ShouldBe("see AW-1-A9, AW-1-B9 and AW-1-A9.AW-1-A9");

    [Fact]
    public void Expand_is_not_greedy_across_markers() =>
        TextMarkers.Expand("{@a}} {@b}", Resolve).ShouldBe("AW-1-A9} AW-1-B9");

    [Fact]
    public void Expand_leaves_text_without_markers_alone() =>
        TextMarkers.Expand("plain {T1} {\"a\":1}", Resolve).ShouldBe("plain {T1} {\"a\":1}");

    [Fact]
    public void Escaped_marker_stays_literal_and_is_not_reported()
    {
        const string text = "write \\{@k} to refer";

        TextMarkers.Expand(text, Resolve).ShouldBe("write {@k} to refer");
        TextMarkers.KeysIn(text).ShouldBeEmpty();
    }

    [Fact]
    public void Escape_covers_only_the_marker_it_precedes() =>
        TextMarkers.Expand("\\{@a} {@a}", Resolve).ShouldBe("{@a} AW-1-A9");

    [Fact]
    public void KeysIn_lists_each_key_once_in_order() =>
        TextMarkers.KeysIn("{@b} {@a} {@b}").ShouldBe(["b", "a"]);

    [Theory]
    [InlineData("{T1}")]
    [InlineData("{\"a\": {\"b\": 1}}")]
    [InlineData("{@}")]
    [InlineData("{@bad key}")]
    [InlineData("{@1a}")]
    [InlineData("{@k")]
    [InlineData("@k}")]
    [InlineData("{ @k}")]
    public void KeysIn_ignores_what_is_not_a_marker(string text)
    {
        TextMarkers.KeysIn(text).ShouldBeEmpty();
        TextMarkers.Expand(text, _ => throw new InvalidOperationException("must not resolve")).ShouldBe(text);
    }

    [Fact]
    public void Marker_key_follows_the_key_grammar_length()
    {
        TextMarkers.KeysIn($"{{@{new string('a', 64)}}}").Count.ShouldBe(1);
        TextMarkers.KeysIn($"{{@{new string('a', 65)}}}").ShouldBeEmpty();
    }
}
