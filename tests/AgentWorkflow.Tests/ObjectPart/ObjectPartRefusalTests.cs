using System.Text.Json.Nodes;
using AgentWorkflow.Application;
using AgentWorkflow.Tests.Mcp.Reading;
using ModelContextProtocol.Protocol;
using Shouldly;
using static AgentWorkflow.Tests.ObjectPart.ObjectPartSubmitTests;

namespace AgentWorkflow.Tests.ObjectPart;

// Refusals and in-place amends of the capped object part. Messages are the engine's own wording, asserted exactly.
public class ObjectPartRefusalTests
{
    private const string Prefix = "No condition passed for 'submit' in state 'drafting'. Condition 'output-valid' is not met: ";
    private const string AmendPrefix = "No condition passed for 'submit' in state 'drafted'. Condition 'output-valid' is not met: ";

    // Every problem of one refusal, in order: the text after the fixed prefix, split on "; ".
    private static string[] Problems(CallToolResult refused, string prefix)
    {
        refused.IsError.ShouldBe(true);
        var violations = TestServer.Json(refused).GetProperty("violations");
        violations.GetArrayLength().ShouldBe(1);
        violations[0].GetProperty("code").GetString().ShouldBe("schema-invalid");
        var message = violations[0].GetProperty("message").GetString()!;
        message.ShouldStartWith(prefix);
        var result = message[prefix.Length..].TrimEnd('.').Split("; ");
        return result;
    }

    // A refusal writes nothing: the item stays in drafting and holds no design.
    private static async Task AssertNothingWrittenAsync(TestServer server)
    {
        var item = TestServer.Json(await server.CallAsync(ToolNames.GetItem, new() { ["item"] = ItemId }));
        item.GetProperty("state").GetString().ShouldBe("drafting");
        item.GetProperty("parts").TryGetProperty("design", out _).ShouldBeFalse();
    }

    private static async Task<string[]> RefusedProblemsAsync(Action<JsonObject> corrupt)
    {
        await using var server = await StartAsync();
        var design = Design();
        corrupt(design);

        var refused = await SubmitAsync(server, "drafted", design);

        var result = Problems(refused, Prefix);
        await AssertNothingWrittenAsync(server);
        return result;
    }

    [Fact]
    public async Task Over_length_text_is_refused_naming_path_and_length()
    {
        var problems = await RefusedProblemsAsync(d => d["approach"] = new string('a', 41));

        problems.ShouldBe(["$.design.approach: String instance's length is 41 which is greater than '40'"]);
    }

    [Fact]
    public async Task Two_over_cap_fields_are_all_reported_in_one_refusal()
    {
        var problems = await RefusedProblemsAsync(d =>
        {
            d["approach"] = new string('a', 41);
            d["flow"] = new string('f', 61);
        });

        problems.ShouldBe(
        [
            "$.design.approach: String instance's length is 41 which is greater than '40'",
            "$.design.flow: String instance's length is 61 which is greater than '60'",
        ]);
    }

    [Fact]
    public async Task List_over_item_cap_is_refused_naming_path_and_cap()
    {
        var problems = await RefusedProblemsAsync(d => d["contracts"] = new JsonArray("a", "b", "c", "d"));

        problems.ShouldBe(["$.design.contracts: Array length: 4 is greater than '3'"]);
    }

    [Fact]
    public async Task Missing_required_subfield_is_refused_naming_the_part_path()
    {
        var problems = await RefusedProblemsAsync(d => d.Remove("approach"));

        problems.ShouldBe(["$.design: Instance does not contain required property 'approach'"]);
    }

    [Fact]
    public async Task Undeclared_subfield_is_refused_naming_its_path()
    {
        var problems = await RefusedProblemsAsync(d => d["extra"] = "x");

        problems.ShouldBe(["$.design.extra: Boolean false json schema occurs"]);
    }

    [Fact]
    public async Task Nested_reuses_entry_with_extra_key_is_refused_naming_the_nested_path()
    {
        var problems = await RefusedProblemsAsync(d =>
            d["reuses"] = new JsonArray(new JsonObject { ["path"] = "p", ["symbol"] = "s", ["how"] = "h", ["zzz"] = 1 }));

        problems.ShouldBe(["$.design.reuses[0].zzz: Boolean false json schema occurs"]);
    }

    [Fact]
    public async Task Nested_reuses_entry_missing_keys_is_refused_for_each_missing_key()
    {
        var problems = await RefusedProblemsAsync(d => d["reuses"] = new JsonArray(new JsonObject { ["path"] = "p" }));

        problems.ShouldBe(
        [
            "$.design.reuses[0]: Instance does not contain required property 'symbol'",
            "$.design.reuses[0]: Instance does not contain required property 'how'",
        ]);
    }

    [Fact]
    public async Task Wrong_type_null_and_empty_string_are_each_refused_with_a_path()
    {
        var wrongType = await RefusedProblemsAsync(d => d["approach"] = 5);
        var nullList = await RefusedProblemsAsync(d => d["risks"] = null);
        var empty = await RefusedProblemsAsync(d => d["approach"] = "");

        wrongType.ShouldBe(["$.design.approach: Expected type(s): 'String' but actual is 'Number'"]);
        nullList.ShouldBe(["$.design.risks: Expected type(s): 'Array' but actual is 'Null'"]);
        empty.ShouldBe(["$.design.approach: String instance's length is 0 which is less than '1'"]);
    }

    [Fact]
    public async Task Amend_over_cap_is_refused_and_the_stored_part_is_unchanged()
    {
        await using var server = await StartAsync();
        var stored = Design();
        (await SubmitAsync(server, "drafted", stored)).IsError.ShouldNotBe(true);
        var over = Design();
        over["flow"] = new string('f', 61);

        var refused = await SubmitAsync(server, "design-amend", over);

        Problems(refused, AmendPrefix).ShouldBe(["$.design.flow: String instance's length is 61 which is greater than '60'"]);
        JsonNode.Parse((await StoredDesignAsync(server)).GetRawText())!.ToJsonString().ShouldBe(stored.ToJsonString());
    }

    [Fact]
    public async Task Amend_within_caps_stores_the_amended_object()
    {
        await using var server = await StartAsync();
        (await SubmitAsync(server, "drafted", Design())).IsError.ShouldNotBe(true);
        var amended = Design("Amended approach", "Amended flow");

        var result = await SubmitAsync(server, "design-amend", amended);

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        JsonNode.Parse((await StoredDesignAsync(server)).GetRawText())!.ToJsonString().ShouldBe(amended.ToJsonString());
    }

    // Submit carries no read token, so an amend cannot be refused as stale: the later write wins. Recorded as observed.
    [Fact]
    public async Task Amend_has_no_stale_check_so_the_later_amend_wins()
    {
        await using var server = await StartAsync();
        (await SubmitAsync(server, "drafted", Design())).IsError.ShouldNotBe(true);
        var first = Design("First amend", "First");
        var second = Design("Second amend", "Second");

        (await SubmitAsync(server, "design-amend", first)).IsError.ShouldNotBe(true);
        (await SubmitAsync(server, "design-amend", second)).IsError.ShouldNotBe(true);

        JsonNode.Parse((await StoredDesignAsync(server)).GetRawText())!.ToJsonString().ShouldBe(second.ToJsonString());
    }

    // Tells replace from a deep merge: an object nested in a list must vanish, not survive beside the new ones.
    [Fact]
    public async Task Amend_dropping_a_nested_reuses_entry_removes_it()
    {
        await using var server = await StartAsync();
        var original = Design();
        original["reuses"] = new JsonArray(
            new JsonObject { ["path"] = "src/A.cs", ["symbol"] = "A.B", ["how"] = "call it" },
            new JsonObject { ["path"] = "src/Z.cs", ["symbol"] = "Z.Y", ["how"] = "wrap it" });
        (await SubmitAsync(server, "drafted", original)).IsError.ShouldNotBe(true);
        var amended = Design();
        amended["reuses"] = new JsonArray(new JsonObject { ["path"] = "src/A.cs", ["symbol"] = "A.B", ["how"] = "call it" });

        (await SubmitAsync(server, "design-amend", amended)).IsError.ShouldNotBe(true);

        var stored = await StoredDesignAsync(server);
        stored.GetProperty("reuses").GetArrayLength().ShouldBe(1);
        stored.GetRawText().ShouldNotContain("Z.Y");
    }
}
