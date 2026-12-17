using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Agents.Cli;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents.Cli;

// Per-kind usage split and the result event's stop reason.
public sealed class StreamJsonTrackerTests
{
    private static string Result(string usage, string? extra = null) =>
        "{\"type\":\"result\"" + (usage.Length > 0 ? ",\"usage\":" + usage : "") + (extra is null ? "" : "," + extra) + "}";

    private static string Assistant(string id, string usage, string? stopReason = null) =>
        "{\"type\":\"assistant\",\"message\":{\"id\":\"" + id + "\",\"usage\":" + usage
        + (stopReason is null ? "" : ",\"stop_reason\":\"" + stopReason + "\"") + "}}";

    private static StreamJsonTracker Fed(params string[] lines)
    {
        var tracker = new StreamJsonTracker();
        foreach (var line in lines)
        {
            tracker.Feed(line);
        }

        return tracker;
    }

    [Fact]
    public void A_result_event_gives_the_four_usage_fields_and_tokens_without_cache_reads()
    {
        var tracker = Fed(Result("""{"input_tokens":100,"output_tokens":50,"cache_creation_input_tokens":20,"cache_read_input_tokens":300}"""));

        tracker.Usage.ShouldBe(new TokenUsage(100, 50, 20, 300));
        tracker.Tokens.ShouldBe(170);
    }

    [Fact]
    public void Input_plus_output_plus_cache_creation_equals_tokens_when_the_result_event_is_the_source()
    {
        var tracker = Fed(Result("""{"input_tokens":100,"output_tokens":50,"cache_creation_input_tokens":20,"cache_read_input_tokens":300}"""));

        var usage = tracker.Usage.ShouldNotBeNull();
        (usage.Input + usage.Output + usage.CacheCreation).ShouldBe(tracker.Tokens);
    }

    [Fact]
    public void Per_message_usage_larger_than_the_result_is_the_single_source_for_tokens_and_all_four_fields()
    {
        var tracker = Fed(
            Assistant("m1", """{"input_tokens":100,"output_tokens":40,"cache_creation_input_tokens":10,"cache_read_input_tokens":200}"""),
            Assistant("m2", """{"input_tokens":60,"output_tokens":30,"cache_creation_input_tokens":0,"cache_read_input_tokens":250}"""),
            Result("""{"input_tokens":50,"output_tokens":20,"cache_creation_input_tokens":5,"cache_read_input_tokens":9999}"""));

        tracker.Tokens.ShouldBe(240);
        var usage = tracker.Usage.ShouldNotBeNull();
        usage.ShouldBe(new TokenUsage(160, 70, 10, 450));
        (usage.Input + usage.Output + usage.CacheCreation).ShouldBe(tracker.Tokens);
    }

    [Fact]
    public void A_larger_result_total_and_a_tie_both_take_every_field_from_the_result_event()
    {
        var larger = Fed(
            Assistant("m1", """{"input_tokens":10,"output_tokens":5,"cache_creation_input_tokens":0,"cache_read_input_tokens":7}"""),
            Result("""{"input_tokens":100,"output_tokens":50,"cache_creation_input_tokens":20,"cache_read_input_tokens":300}"""));
        var tie = Fed(
            Assistant("m1", """{"input_tokens":100,"output_tokens":50,"cache_creation_input_tokens":20,"cache_read_input_tokens":1}"""),
            Result("""{"input_tokens":90,"output_tokens":60,"cache_creation_input_tokens":20,"cache_read_input_tokens":300}"""));

        larger.Usage.ShouldBe(new TokenUsage(100, 50, 20, 300));
        larger.Tokens.ShouldBe(170);
        tie.Usage.ShouldBe(new TokenUsage(90, 60, 20, 300));
        tie.Tokens.ShouldBe(170);
    }

    [Fact]
    public void A_message_id_repeated_across_events_counts_once_and_the_greatest_total_supplies_all_four_fields()
    {
        var tracker = Fed(
            Assistant("m1", """{"input_tokens":10,"output_tokens":1,"cache_creation_input_tokens":0,"cache_read_input_tokens":500}"""),
            Assistant("m1", """{"input_tokens":10,"output_tokens":40,"cache_creation_input_tokens":5,"cache_read_input_tokens":600}"""),
            Assistant("m1", """{"input_tokens":10,"output_tokens":2,"cache_creation_input_tokens":0,"cache_read_input_tokens":700}"""));

        tracker.Usage.ShouldBe(new TokenUsage(10, 40, 5, 600));
        tracker.Tokens.ShouldBe(55);
    }

    [Fact]
    public void A_field_the_agent_did_not_report_stays_null_while_the_others_are_set()
    {
        var tracker = Fed(Result("""{"input_tokens":100,"output_tokens":50,"cache_creation_input_tokens":20}"""));

        tracker.Usage.ShouldBe(new TokenUsage(100, 50, 20, null));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"300\"")]
    [InlineData("-5")]
    [InlineData("{\"a\":1}")]
    public void A_cache_read_that_is_null_a_string_negative_or_an_object_is_unreported(string cacheRead)
    {
        var tracker = new StreamJsonTracker();

        Should.NotThrow(() => tracker.Feed(Result($$"""{"input_tokens":100,"output_tokens":50,"cache_creation_input_tokens":20,"cache_read_input_tokens":{{cacheRead}}}""")));

        tracker.Usage.ShouldBe(new TokenUsage(100, 50, 20, null));
        tracker.Tokens.ShouldBe(170);
    }

    [Fact]
    public void A_stream_with_no_usage_has_unknown_usage_and_tokens_and_no_stop_reason()
    {
        var tracker = Fed("""{"type":"system","subtype":"init"}""", """{"type":"assistant","message":{"id":"m1"}}""", Result(""));

        tracker.Usage.ShouldBeNull();
        tracker.Tokens.ShouldBeNull();
        tracker.StopReason.ShouldBeNull();
    }

    [Fact]
    public void A_result_with_only_cache_reads_reports_the_cache_read_alone_and_unknown_tokens()
    {
        var tracker = Fed(Result("""{"cache_read_input_tokens":999}"""));

        tracker.Usage.ShouldBe(new TokenUsage(null, null, null, 999));
        tracker.Tokens.ShouldBeNull();
    }

    [Fact]
    public void The_stop_reason_is_the_result_events_field_and_assistant_messages_are_ignored()
    {
        var tracker = Fed(
            Assistant("m1", """{"input_tokens":1}""", stopReason: "tool_use"),
            Result("""{"input_tokens":1}""", $"\"{StreamJsonTracker.StopReasonField}\":\"end_turn\""));

        tracker.StopReason.ShouldBe("end_turn");
    }

    [Fact]
    public void The_result_stop_reason_field_name_is_pinned()
    {
        StreamJsonTracker.StopReasonField.ShouldBe("stop_reason");
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("Weird-Value ")]
    [InlineData("a \\\"quoted\\\"\\nvalue")]
    public void An_unusual_stop_reason_is_returned_verbatim(string wire)
    {
        var tracker = Fed(Result("""{"input_tokens":1}""", $"\"{StreamJsonTracker.StopReasonField}\":\"{wire}\""));

        tracker.StopReason.ShouldBe(System.Text.Json.JsonSerializer.Deserialize<string>($"\"{wire}\""));
    }

    [Fact]
    public void A_result_without_the_stop_reason_field_has_none_even_when_assistant_messages_carry_one()
    {
        var tracker = Fed(Assistant("m1", """{"input_tokens":1}""", stopReason: "tool_use"), Result("""{"input_tokens":1}"""));

        tracker.StopReason.ShouldBeNull();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("7")]
    [InlineData("{\"a\":1}")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    public void A_null_non_string_or_blank_stop_reason_is_none(string value)
    {
        var tracker = Fed(Result("""{"input_tokens":1}""", $"\"{StreamJsonTracker.StopReasonField}\":{value}"));

        tracker.StopReason.ShouldBeNull();
    }
}
