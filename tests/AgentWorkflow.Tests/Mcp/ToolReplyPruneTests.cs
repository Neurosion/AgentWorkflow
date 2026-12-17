using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Core.Contracts;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp;

// The prune pass every tool reply goes through: null, [] and {} keys leave at any depth; array elements and falsy values stay.
public sealed class ToolReplyPruneTests
{
    private static readonly IReadOnlySet<string> NoKeep = new HashSet<string>();

    private static string Prune(string json, params string[] keep) =>
        ToolReply.Pruned(JsonNode.Parse(json), keep.ToHashSet())?.ToJsonString(ToolReply.JsonOptions) ?? "null";

    private static JsonNode Parse(string text) => JsonNode.Parse(text)!;

    private sealed record Wide(string? A, string[]? B, string? C, int[]? Empty, bool F = false);

    // TC1
    [Fact]
    public void TC1_null_empty_array_and_empty_object_keys_are_dropped_at_the_top_level() =>
        Prune("""{"a":null,"b":[],"c":{},"d":"x"}""").ShouldBe("""{"d":"x"}""");

    // TC2
    [Fact]
    public void TC2_pruning_is_bottom_up_so_an_emptied_object_is_dropped() =>
        Prune("""{"a":{"b":{"c":null}},"d":{"e":[],"f":1}}""").ShouldBe("""{"d":{"f":1}}""");

    // TC3
    [Fact]
    public void TC3_array_elements_stay_at_their_index_while_keys_inside_are_pruned()
    {
        var xs = Parse(Prune("""{"xs":[{"k":null,"v":1},{"k":null},null,[]]}"""))["xs"]!.AsArray();

        xs.Count.ShouldBe(4);
        xs[0]!.ToJsonString().ShouldBe("""{"v":1}""");
        xs[1]!.ToJsonString().ShouldBe("{}");
        xs[2].ShouldBeNull();
        xs[3]!.ToJsonString().ShouldBe("[]");
    }

    // TC4
    [Fact]
    public void TC4_an_array_whose_elements_all_prune_is_kept() =>
        Prune("""{"xs":[{"k":null}]}""").ShouldBe("""{"xs":[{}]}""");

    // TC5
    [Theory]
    [InlineData("""{"a":null,"b":[],"c":{},"d":"x"}""")]
    [InlineData("""{"a":{"b":{"c":null}},"d":{"e":[],"f":1}}""")]
    [InlineData("""{"xs":[{"k":null,"v":1},{"k":null},null,[]]}""")]
    [InlineData("""{"xs":[{"k":null}]}""")]
    public void TC5_pruning_twice_changes_nothing(string json)
    {
        var once = Prune(json);

        Prune(once).ShouldBe(once);
    }

    // TC6
    [Fact]
    public void TC6_falsy_values_are_kept()
    {
        const string json = """{"dryRun":false,"truncated":false,"n":0,"s":"","z":0.0,"nested":{"f":false}}""";

        Prune(json).ShouldBe(json);
    }

    // TC7
    [Fact]
    public void TC7_a_reply_that_prunes_to_nothing_is_an_empty_object()
    {
        var empty = ToolReply.From(Outcome.Ok(new { A = (string?)null, B = Array.Empty<int>() }));
        empty.Text.ShouldBe("{}");
        empty.IsError.ShouldBeFalse();
        ToolReply.Pruned(JsonNode.Parse("{}"), NoKeep).ShouldBeNull();
        ToolReply.Pruned(null, NoKeep).ShouldBeNull();
    }

    // TC8
    [Fact]
    public void TC8_every_factory_prunes()
    {
        var value = new Wide(null, [], "kept", null);
        var selection = new ReplySelection(new HashSet<string> { "a", "b", "c" });

        var texts = new[]
        {
            ToolReply.From(Outcome.Ok(value)).Text,
            ToolReply.From(Outcome.Ok(value), selection).Text,
            ToolReply.Listing(Outcome.Ok(value)).Text,
        };

        foreach (var text in texts)
        {
            text.ShouldNotContain("\"a\"");
            text.ShouldNotContain("\"b\"");
            text.ShouldNotContain("\"empty\"");
            text.ShouldContain("\"c\":\"kept\"");
        }

        var error = ToolReply.Error([new Violation("rejected", "No.", null)]);
        error.IsError.ShouldBeTrue();
        error.Text.ShouldContain("\"code\":\"rejected\"");
        error.Text.ShouldContain("\"message\":\"No.\"");
        error.Text.ShouldNotContain("target");
        error.Text.ShouldNotContain("rules");
    }

    // TC9
    [Fact]
    public void TC9_a_schema_payload_comes_back_unchanged_while_keys_around_it_are_pruned()
    {
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"x":{"const":null},"y":{"type":"array","items":{}},"z":{"default":null}},"required":[]}""").RootElement;

        var reply = ToolReply.From(Outcome.Ok<IReadOnlyList<CreateOfferView>>([new CreateOfferView("t", schema, [])]));

        var offer = Parse(reply.Text)["items"]![0]!.AsObject();
        offer.ContainsKey("binds").ShouldBeFalse();
        JsonNode.DeepEquals(offer["schema"], JsonNode.Parse(schema.GetRawText())).ShouldBeTrue(offer["schema"]!.ToJsonString());
    }

    // TC11
    [Fact]
    public void TC11_listing_keeps_an_empty_result_key_and_drops_a_null_one()
    {
        var reply = ToolReply.Listing(Outcome.Ok(new { Items = Array.Empty<string>(), Counts = (string[]?)null, Truncated = false }), "items", "counts");

        reply.Text.ShouldBe("""{"items":[],"truncated":false}""");
    }

    // TC12
    [Fact]
    public void TC12_a_kept_key_applies_only_at_the_top_level()
    {
        var reply = ToolReply.Listing(Outcome.Ok(new { Items = new[] { new { Items = Array.Empty<string>(), X = (string?)null } }, Other = Array.Empty<string>() }), "items");

        reply.Text.ShouldBe("""{"items":[{}]}""");
    }

    // TC13
    [Fact]
    public void TC13_a_wrapped_list_always_keeps_items()
    {
        ToolReply.From(Outcome.Ok(Array.Empty<string>())).Text.ShouldBe("""{"items":[]}""");
        ToolReply.From(Outcome.Ok(new[] { new { A = (string?)null, B = 1 } })).Text.ShouldBe("""{"items":[{"b":1}]}""");
    }
}
