using System.Text.Json;
using AgentWorkflow.Mcp;
using AgentWorkflow.Tests.Workflows;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Argument failures end to end: MCP client → filters → schema check, before any tool code or store access.
public class ArgumentValidationTests
{
    private string _root = "";

    private async Task<TestServer> Start(string role = "dev")
    {
        var config = TestServer.Config();
        _root = config["Store:File:Root"]!;
        var server = await TestServer.StartAsync(role, config: config);
        await server.SeedAsync("STORY-001", "working", "story");
        return server;
    }

    private string[] StoreFiles() => [.. Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Order()];

    // The parameter list an agent is told, derived from the schema ListTools publishes (token included once, by the listing).
    internal static async Task<string> ExpectedParameters(TestServer server, string tool)
    {
        var listed = (await server.Client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken)).Tools
            .Single(t => t.Name == tool).InputSchema;
        var required = listed.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        var parameters = listed.GetProperty("properties").EnumerateObject().Select(p =>
        {
            var type = p.Value.GetProperty("type");
            var name = type.ValueKind == JsonValueKind.Array
                ? string.Join(" or ", type.EnumerateArray().Select(t => t.GetString()).Where(t => t != "null"))
                : type.GetString();
            return $"{p.Name} ({name}, {(required.Contains(p.Name) ? "required" : "optional")})";
        });
        return $"Expected parameters: {string.Join(", ", parameters)}.";
    }

    internal static (string Code, string Message, string? Target) Only(CallToolResult result)
    {
        var violation = TestServer.Json(result).GetProperty("violations").EnumerateArray().Single();
        return (
            violation.GetProperty("code").GetString()!,
            violation.GetProperty("message").GetString()!,
            violation.TryGetProperty("target", out var target) ? target.GetString() : null);
    }

    private static IEnumerable<string?> Codes(CallToolResult result) =>
        TestServer.Json(result).TryGetProperty("violations", out var v) ? v.EnumerateArray().Select(x => x.GetProperty("code").GetString()) : [];

    [Fact]
    public async Task A_missing_required_argument_names_it_what_was_received_and_the_expected_parameters()
    {
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.GetItem);

        result.IsError.ShouldBe(true);
        Only(result).ShouldBe((
            "invalid-argument",
            $"Missing required argument 'item'. Received: (none). {await ExpectedParameters(server, ToolNames.GetItem)}",
            "item"));
        (await ExpectedParameters(server, ToolNames.ClaimNext)).ShouldBe("Expected parameters: item (string, optional), include (array, optional), token (string, required).");
    }

    [Fact]
    public async Task With_two_arguments_missing_the_first_in_schema_order_is_named()
    {
        await using var server = await Start();

        var none = Only(await server.CallAsync(ToolNames.GetContext));
        var itemOnly = Only(await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "STORY-001" }));

        none.Target.ShouldBe("item");
        none.Message.ShouldStartWith("Missing required argument 'item'. Received: (none).");
        itemOnly.Target.ShouldBe("stage");
        itemOnly.Message.ShouldStartWith("Missing required argument 'stage'. Received: item.");
    }

    [Fact]
    public async Task A_misnamed_argument_is_reported_missing_and_the_received_name_is_shown()
    {
        await using var server = await Start();

        var violation = Only(await server.CallAsync(ToolNames.GetItem, new() { ["id"] = "STORY-001" }));

        violation.Code.ShouldBe("invalid-argument");
        violation.Target.ShouldBe("item");
        violation.Message.ShouldStartWith("Missing required argument 'item'. Received: id. Expected parameters:");
    }

    [Fact]
    public async Task Argument_names_are_case_sensitive()
    {
        await using var server = await Start();

        var violation = Only(await server.CallAsync(ToolNames.GetItem, new() { ["Item"] = "STORY-001" }));

        violation.Target.ShouldBe("item");
        violation.Message.ShouldStartWith("Missing required argument 'item'. Received: Item.");
    }

    [Fact]
    public async Task A_very_long_received_name_is_truncated_in_the_message()
    {
        await using var server = await Start();
        var longName = new string('x', 1000);

        var violation = Only(await server.CallAsync(ToolNames.GetItem, new() { [longName] = 1 }));

        violation.Message.ShouldContain($"Received: {new string('x', 100)}...");
        violation.Message.ShouldNotContain(new string('x', 101));
    }

    [Fact]
    public async Task An_undeclared_extra_argument_alongside_the_required_ones_is_not_a_failure()
    {
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001", ["bogus"] = 1 });

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
    }

    [Theory]
    [InlineData(1, "number")]
    [InlineData(true, "boolean")]
    [InlineData(null, "null")]
    public async Task A_required_string_given_another_kind_names_the_argument_and_both_kinds(object? value, string got)
    {
        await using var server = await Start();

        var violation = Only(await server.CallAsync(ToolNames.GetItem, new() { ["item"] = value }));

        violation.Code.ShouldBe("invalid-argument");
        violation.Target.ShouldBe("item");
        violation.Message.ShouldBe($"Argument 'item' must be string, got {got}. {await ExpectedParameters(server, ToolNames.GetItem)}");
    }

    [Theory]
    [MemberData(nameof(ContainerValues))]
    public async Task A_required_string_given_an_object_or_array_is_refused(string json, string got)
    {
        await using var server = await Start();

        var violation = Only(await server.CallAsync(ToolNames.GetItem, new() { ["item"] = JsonDocument.Parse(json).RootElement }));

        violation.Target.ShouldBe("item");
        violation.Message.ShouldStartWith($"Argument 'item' must be string, got {got}.");
    }

    public static TheoryData<string, string> ContainerValues => new() { { "{}", "object" }, { "[]", "array" } };

    [Fact]
    public async Task An_optional_argument_of_the_wrong_kind_is_refused_and_omitted_or_null_is_fine()
    {
        await using var server = await Start();

        var wrong = Only(await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "STORY-001", ["stage"] = "working", ["parent"] = "yes" }));
        var omitted = await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "STORY-001", ["stage"] = "working" });
        var nulled = await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "STORY-001", ["stage"] = "working", ["part"] = null });

        wrong.Target.ShouldBe("parent");
        wrong.Message.ShouldBe($"Argument 'parent' must be boolean, got string. {await ExpectedParameters(server, ToolNames.GetContext)}");
        Codes(omitted).ShouldNotContain("invalid-argument");
        Codes(nulled).ShouldNotContain("invalid-argument");
    }

    [Fact]
    public async Task A_nested_element_of_the_wrong_kind_fails_the_top_level_argument()
    {
        await using var server = await Start();

        var inArray = Only(await server.CallAsync(ToolNames.QueryWorkItems, new() { ["parts"] = new Dictionary<string, object> { ["tags"] = new object[] { "a" } } }));
        var inObject = Only(await server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, object> { ["type"] = 1 } }));

        inArray.Target.ShouldBe("parts");
        inArray.Message.ShouldStartWith("Argument 'parts.tags' must be string, got array.");
        inObject.Target.ShouldBe("fields");
        inObject.Message.ShouldStartWith("Argument 'fields.type' must be string, got number.");
    }

    [Fact]
    public async Task An_empty_required_string_is_present_and_typed_so_not_an_argument_failure()
    {
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "" });

        Only(result).Code.ShouldNotBe("invalid-argument");
    }

    [Fact]
    public async Task Role_denial_wins_over_a_missing_argument()
    {
        await using var server = await Start("dev");

        var violation = Only(await server.CallAsync(ToolNames.Assign));

        violation.Code.ShouldBe("role-denied");
    }

    [Fact]
    public async Task A_refused_call_writes_nothing_and_repeats_identically()
    {
        await using var server = await Start();
        var files = StoreFiles();
        var stamps = files.Select(f => File.GetLastWriteTimeUtc(f)).ToList();

        var first = Only(await server.CallAsync(ToolNames.GetItem));
        var second = Only(await server.CallAsync(ToolNames.GetItem));

        second.ShouldBe(first);
        StoreFiles().ShouldBe(files);
        StoreFiles().Select(f => File.GetLastWriteTimeUtc(f)).ShouldBe(stamps);
    }

    [Fact]
    public async Task The_violation_has_exactly_code_message_and_target()
    {
        await using var server = await Start();

        var violation = TestServer.Json(await server.CallAsync(ToolNames.GetItem)).GetProperty("violations")[0];

        violation.EnumerateObject().Select(p => p.Name).ShouldBe(["code", "message", "target"], ignoreOrder: true);
    }
}
