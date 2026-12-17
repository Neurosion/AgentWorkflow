using System.Text.Json.Nodes;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Tools;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.ReplySize;

// Reply sizes after callers choose reply parts, against the golden before-replies of the same fixture story.
public sealed class ReplySizeMeasureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const double GetItemShareLimit = 0.20;

    private const double MovesCutBand = 0.05;

    // TC24
    [Fact]
    public async Task TC24_default_get_item_is_at_most_a_fifth_of_the_golden_size()
    {
        var golden = Reply(ReplyGolden.Read(), ToolNames.GetItem);
        var after = Reply(await ReplyCapture.RunAsync(ReplyIncludes.Defaults, Ct), ToolNames.GetItem);

        var limit = GetItemShareLimit * golden.Chars;
        Report(golden, after, $"limit {limit:0.#}");

        ((double)after.Chars).ShouldBeLessThanOrEqualTo(limit);
    }

    // TC25
    [Theory]
    [InlineData(ToolNames.ClaimNext)]
    [InlineData(ToolNames.Submit)]
    public async Task TC25_default_claim_and_submit_are_the_golden_size_without_its_moves(string tool)
    {
        var golden = Reply(PrunedGolden(), tool);
        var after = Reply(await ReplyCapture.RunAsync(ReplyIncludes.Defaults, Ct), tool);

        var target = golden.Chars - golden.MoveChars;
        var low = (1 - MovesCutBand) * target;
        var high = (1 + MovesCutBand) * target;
        Report(golden, after, $"target {target}, band {low:0.#}..{high:0.#}");

        after.Chars.ShouldBeInRange((int)Math.Ceiling(low), (int)Math.Floor(high));
    }

    // TC26
    [Theory]
    [InlineData(ToolNames.GetItem)]
    [InlineData(ToolNames.ClaimNext)]
    [InlineData(ToolNames.Submit)]
    public async Task TC26_every_selectable_part_gives_back_the_golden_keys_and_moves(string tool)
    {
        var golden = JsonNode.Parse(Reply(PrunedGolden(), tool).Text)!.AsObject();
        var after = JsonNode.Parse(Reply(await ReplyCapture.RunAsync(ReplyIncludes.EveryPart, Ct), tool).Text)!.AsObject();

        after.Select(p => p.Key).ShouldBe(golden.Select(p => p.Key), ignoreOrder: true);
        JsonNode.DeepEquals(after["moves"], golden["moves"]).ShouldBeTrue();
    }

    // Default submit and get_item reply sizes (chars): before = the code before the prune, after = the recorded figure the code must stay at or below.
    private const int SubmitBefore = 185;
    private const int SubmitAfter = 134;
    private const int GetItemBefore = 217;
    private const int GetItemAfter = 217;

    // TC22
    [Theory]
    [InlineData(ToolNames.Submit, SubmitBefore, SubmitAfter)]
    [InlineData(ToolNames.GetItem, GetItemBefore, GetItemAfter)]
    public async Task TC22_default_reply_sizes_are_pinned_below_the_before_figure(string tool, int before, int after)
    {
        var actual = Reply(await ReplyCapture.RunAsync(ReplyIncludes.Defaults, Ct), tool).Chars;

        actual.ShouldBeLessThanOrEqualTo(after, $"{tool} actual {actual}");
        // The default get_item reply of the fixture story (root item, nothing empty) has nothing to prune; the others shrink.
        if (tool == ToolNames.GetItem) after.ShouldBeLessThanOrEqualTo(before, tool); else after.ShouldBeLessThan(before, tool);
    }

    // The pre-prune golden file through the same Pruned and JSON options as a live reply: the comparison then shows only what the prune does not explain.
    private static IReadOnlyList<CapturedReply> PrunedGolden() =>
        [.. ReplyGolden.Read().Select(r =>
        {
            var text = ToolReply.Pruned(JsonNode.Parse(r.Text), new HashSet<string>())!.ToJsonString(ToolReply.JsonOptions);
            return new CapturedReply(r.Tool, text.Length, ReplyGolden.MoveChars(text), text);
        })];

    private static CapturedReply Reply(IReadOnlyList<CapturedReply> replies, string tool) => replies.Single(r => r.Tool == tool);

    private static void Report(CapturedReply golden, CapturedReply after, string check) =>
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{after.Tool}: before {golden.Chars} (moves {golden.MoveChars}), after {after.Chars}, ratio {(double)after.Chars / golden.Chars:0.000}, {check}");
}
