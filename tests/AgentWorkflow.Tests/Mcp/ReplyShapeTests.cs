using System.Text.Json;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp;

public class ReplyShapeTests
{
    public static TheoryData<string> ShapeNames => ["claim_next", "get_item", "submit", "create_item"];

    private static ReplyShape ShapeOf(string tool) => tool switch
    {
        "claim_next" => ReplyShapes.ClaimNext,
        "get_item" => ReplyShapes.GetItem,
        "submit" => ReplyShapes.Submit,
        "create_item" => ReplyShapes.CreateItem,
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, null),
    };

    private static IReadOnlySet<string> Keys(ReplyShape shape, IReadOnlyList<string>? include)
    {
        var outcome = shape.Select(include);
        outcome.IsOk.ShouldBeTrue();
        var result = outcome.Value!.Keys;
        return result;
    }

    private static Violation Refusal(ReplyShape shape, IReadOnlyList<string> include)
    {
        var outcome = shape.Select(include);
        var result = outcome.Violations.ShouldHaveSingleItem();
        return result;
    }

    // TC2
    [Theory]
    [MemberData(nameof(ShapeNames))]
    public void No_include_selects_the_always_keys_and_the_default_parts(string tool)
    {
        var shape = ShapeOf(tool);
        var expected = shape.Always.Concat(shape.Defaults.SelectMany(part => shape.Selectable[part])).ToHashSet(StringComparer.Ordinal);

        Keys(shape, null).ShouldBe(expected, ignoreOrder: true);
    }

    // TC3
    [Theory]
    [MemberData(nameof(ShapeNames))]
    public void Empty_include_selects_the_always_keys_only(string tool)
    {
        var shape = ShapeOf(tool);

        Keys(shape, []).ShouldBe(shape.Always, ignoreOrder: true);
    }

    // TC4
    [Fact]
    public void A_grouped_part_selects_every_key_it_emits()
    {
        var shape = ReplyShapes.GetItem;
        var expected = shape.Always.Concat(["children", "finishedChildren", "claimBlockers", "claimWarnings", "parts", "truncatedParts"]);

        Keys(shape, ["children", "claimBlockers", "parts"]).ShouldBe(expected, ignoreOrder: true);
    }

    // TC5
    [Theory]
    [InlineData("get_item", "bogus", "Unknown reply part 'bogus' for get_item; valid: parts, parent, stageRole, lease, assignee, priority, role, moves, reconcile, claimBlockers, derived, relations, children, history")]
    [InlineData("claim_next", "bogus", "Unknown reply part 'bogus' for claim_next; valid: moves")]
    [InlineData("submit", "bogus", "Unknown reply part 'bogus' for submit; valid: moves")]
    [InlineData("create_item", "moves", "Unknown reply part 'moves' for create_item; valid: none")]
    public void An_unknown_part_is_refused_naming_it_and_the_valid_parts(string tool, string part, string message)
    {
        var violation = Refusal(ShapeOf(tool), [part]);

        violation.ShouldBe(new Violation("invalid-argument", message, "include"));
    }

    // TC6: a part name matches only exactly.
    [Theory]
    [InlineData("Moves")]
    [InlineData("")]
    [InlineData(" moves")]
    public void A_name_that_is_not_exact_is_refused_verbatim(string part)
    {
        var violation = Refusal(ReplyShapes.ClaimNext, [part]);

        violation.Code.ShouldBe("invalid-argument");
        violation.Message.ShouldStartWith($"Unknown reply part '{part}' for claim_next;");
    }

    [Theory]
    [MemberData(nameof(ShapeNames))]
    public void A_null_element_is_refused_as_invalid_argument_not_thrown(string tool)
    {
        var violation = Refusal(ShapeOf(tool), [null!]);

        violation.ShouldBe(new Violation("invalid-argument", $"Reply part in include must be a string, got null, for {tool}", "include"));
    }

    [Fact]
    public void A_long_unknown_name_is_cut_to_the_argument_name_limit_in_the_refusal()
    {
        var violation = Refusal(ReplyShapes.ClaimNext, [new string('x', 150)]);

        violation.Message.ShouldStartWith($"Unknown reply part '{new string('x', 100)}...' for claim_next;");
    }

    // TC6
    [Fact]
    public void A_repeated_part_selects_the_same_keys_as_once() =>
        Keys(ReplyShapes.ClaimNext, ["moves", "moves"]).ShouldBe(Keys(ReplyShapes.ClaimNext, ["moves"]), ignoreOrder: true);

    // TC6
    [Fact]
    public void An_always_sent_name_is_accepted_and_adds_nothing() =>
        Keys(ReplyShapes.ClaimNext, ["state"]).ShouldBe(ReplyShapes.ClaimNext.Always, ignoreOrder: true);

    // TC6
    [Fact]
    public void One_unknown_name_refuses_the_whole_selection() =>
        Refusal(ReplyShapes.ClaimNext, ["bogus", "moves"]).Message.ShouldStartWith("Unknown reply part 'bogus' for claim_next;");

    private sealed record Abc(string A, string B, string? C);

    // TC7
    [Fact]
    public void A_success_reply_keeps_only_the_selected_keys_and_a_null_stays_absent()
    {
        var reply = ToolReply.From(Outcome.Ok(new Abc("a", "b", null)), new ReplySelection(new HashSet<string>(["a", "c"])));

        reply.IsError.ShouldBeFalse();
        reply.Text.ShouldBe("""{"a":"a"}""");
    }

    // TC7b: a refusal ignores the selection.
    [Theory]
    [InlineData("")]
    [InlineData("a")]
    public void An_error_reply_is_unchanged_by_the_selection(string selected)
    {
        string[] keys = selected.Length == 0 ? [] : [selected];
        var outcome = Outcome.Fail<Abc>(new Violation("not-found", "No item.", "X-1"), new Violation("invalid-argument", "Bad.", "include"));

        var reply = ToolReply.From(outcome, new ReplySelection(new HashSet<string>(keys)));

        reply.ShouldBe(ToolReply.From(outcome));
        reply.IsError.ShouldBeTrue();
    }

    private static Type ViewOf(string tool) => tool switch
    {
        "claim_next" => typeof(ClaimView),
        "get_item" => typeof(AgentWorkflow.Application.Views.ItemView),
        "submit" => typeof(SubmitView),
        "create_item" => typeof(CreateItemView),
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, null),
    };

    // TC8: a new view field cannot vanish from replies silently.
    [Theory]
    [MemberData(nameof(ShapeNames))]
    public void Every_serialized_view_key_is_always_sent_or_selectable_once(string tool)
    {
        var shape = ShapeOf(tool);
        var selectableKeys = shape.Selectable.Values.SelectMany(keys => keys).ToList();
        var serialized = JsonSerializerOptions.Web.GetTypeInfo(ViewOf(tool)).Properties.Select(p => p.Name);

        shape.Always.Concat(selectableKeys).ShouldBe(serialized, ignoreOrder: true);
        shape.Always.Intersect(selectableKeys).ShouldBeEmpty();
        shape.Tool.ShouldBe(tool);
    }
}
