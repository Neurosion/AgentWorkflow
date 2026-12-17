using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.ReplySize;

// Reply sizes before callers choose reply parts: the golden file holds the get_item, claim_next and submit replies captured from the
// fixture story on the code before that change, so later size checks compare against a fixed before-size.
public sealed class ReplySizeBaselineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Set to 1 to rewrite the golden file from the current code; only valid on code whose replies still carry moves by default.
    private const string WriteGoldenVariable = "AW_WRITE_REPLY_GOLDEN";

    // TC1
    [Fact]
    public async Task TC1_golden_holds_each_reply_with_its_moves_and_the_capture_is_repeatable()
    {
        var first = await ReplyCapture.RunAsync(Ct);
        var second = await ReplyCapture.RunAsync(Ct);
        if (Environment.GetEnvironmentVariable(WriteGoldenVariable) == "1")
            ReplyGolden.Write(first);

        var golden = ReplyGolden.Read();

        second.Select(r => r.Text).ShouldBe(first.Select(r => r.Text));
        golden.Select(r => r.Tool).ShouldBe(ReplyCapture.Tools);
        foreach (var reply in golden)
        {
            reply.Chars.ShouldBe(reply.Text.Length, reply.Tool); reply.MoveChars.ShouldBe(ReplyGolden.MoveChars(reply.Text), reply.Tool);
            var moves = JsonNode.Parse(reply.Text)!["moves"].ShouldBeOfType<JsonArray>(reply.Tool);
            moves.Count.ShouldBeGreaterThan(0, reply.Tool);
        }
    }
}

// One captured tool reply: its JSON text, its length in UTF-16 chars, and the chars its `moves` property takes.
internal sealed record CapturedReply(string Tool, int Chars, int MoveChars, string Text);

// The golden file next to this test in the source tree: the before-replies and their sizes.
internal static class ReplyGolden
{
    public static string Path => System.IO.Path.Combine(SourceTree.Root, "tests", "AgentWorkflow.Tests", "Mcp", "ReplySize", "reply-size-golden.json");

    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static IReadOnlyList<CapturedReply> Read()
    {
        var text = File.ReadAllText(Path);
        var result = JsonSerializer.Deserialize<List<CapturedReply>>(text, Indented)!;
        return result;
    }

    public static void Write(IReadOnlyList<CapturedReply> replies) =>
        File.WriteAllText(Path, JsonSerializer.Serialize(replies, Indented) + "\n");

    // chars(reply) minus chars(the same compact reply with its `moves` property and one separating comma cut out of the text). Cut from
    // the text, not re-serialized: a re-write changes escaping (a DateTimeOffset's '+' is raw in the reply, escaped by a string re-write).
    // A reply without `moves` (claim and submit unless asked) has none to cut: 0.
    public static int MoveChars(string replyText)
    {
        using var doc = JsonDocument.Parse(replyText);
        if (!doc.RootElement.TryGetProperty("moves", out var moves))
            return 0;

        var raw = moves.GetRawText();
        var property = "\"moves\":" + raw;
        var at = replyText.IndexOf(property, StringComparison.Ordinal);
        var cut = replyText[at + property.Length] == ',' ? property + "," : "," + property;
        var withoutMoves = replyText.Replace(cut, "", StringComparison.Ordinal);
        using var check = JsonDocument.Parse(withoutMoves);
        check.RootElement.TryGetProperty("moves", out _).ShouldBeFalse();
        var result = replyText.Length - withoutMoves.Length;
        return result;
    }
}
