using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Workflows;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Argument failures end to end: MCP client → filters → schema check, before any tool code or store access.
public class ArgumentValidationTests
{
    private readonly FakeVault _vault = new FakeVault().Add("AW-US-1", Notes.Typed("story", "in-progress"));

    private Task<TestServer> Start(string role = "dev") =>
        TestServer.StartAsync(role, replace: s => s.AddSingleton(new HttpClient(_vault.Handler)));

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

        var result = await server.CallAsync(ToolNames.ClaimNext);

        result.IsError.ShouldBe(true);
        Only(result).ShouldBe((
            "invalid-argument",
            $"Missing required argument 'role'. Received: (none). {await ExpectedParameters(server, ToolNames.ClaimNext)}",
            "role"));
        (await ExpectedParameters(server, ToolNames.ClaimNext)).ShouldBe("Expected parameters: role (string, required), token (string, required).");
    }

    [Fact]
    public async Task With_two_arguments_missing_the_first_in_schema_order_is_named()
    {
        await using var server = await Start();

        var none = Only(await server.CallAsync(ToolNames.GetContext));
        var itemOnly = Only(await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "AW-US-1" }));

        none.Target.ShouldBe("item");
        none.Message.ShouldStartWith("Missing required argument 'item'. Received: (none).");
        itemOnly.Target.ShouldBe("stage");
        itemOnly.Message.ShouldStartWith("Missing required argument 'stage'. Received: item.");
    }

    [Fact]
    public async Task A_misnamed_argument_is_reported_missing_and_the_received_name_is_shown()
    {
        await using var server = await Start();

        var violation = Only(await server.CallAsync(ToolNames.GetWorkItem, new() { ["id"] = "AW-US-1" }));

        violation.Code.ShouldBe("invalid-argument");
        violation.Target.ShouldBe("item");
        violation.Message.ShouldStartWith("Missing required argument 'item'. Received: id. Expected parameters:");
    }

    [Fact]
    public async Task Argument_names_are_case_sensitive()
    {
        await using var server = await Start();

        var violation = Only(await server.CallAsync(ToolNames.GetWorkItem, new() { ["Item"] = "AW-US-1" }));

        violation.Target.ShouldBe("item");
        violation.Message.ShouldStartWith("Missing required argument 'item'. Received: Item.");
    }

    [Fact]
    public async Task A_very_long_received_name_is_truncated_in_the_message()
    {
        await using var server = await Start();
        var longName = new string('x', 1000);

        var violation = Only(await server.CallAsync(ToolNames.GetWorkItem, new() { [longName] = 1 }));

        violation.Message.ShouldContain($"Received: {new string('x', 100)}...");
        violation.Message.ShouldNotContain(new string('x', 101));
    }

    [Fact]
    public async Task An_undeclared_extra_argument_alongside_the_required_ones_is_not_a_failure()
    {
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1", ["bogus"] = 1 });

        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
    }

    [Theory]
    [InlineData(1, "number")]
    [InlineData(true, "boolean")]
    [InlineData(null, "null")]
    public async Task A_required_string_given_another_kind_names_the_argument_and_both_kinds(object? value, string got)
    {
        await using var server = await Start();

        var violation = Only(await server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = value }));

        violation.Code.ShouldBe("invalid-argument");
        violation.Target.ShouldBe("item");
        violation.Message.ShouldBe($"Argument 'item' must be string, got {got}. {await ExpectedParameters(server, ToolNames.GetWorkItem)}");
    }

    [Theory]
    [MemberData(nameof(ContainerValues))]
    public async Task A_required_string_given_an_object_or_array_is_refused(string json, string got)
    {
        await using var server = await Start();

        var violation = Only(await server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = JsonDocument.Parse(json).RootElement }));

        violation.Target.ShouldBe("item");
        violation.Message.ShouldStartWith($"Argument 'item' must be string, got {got}.");
    }

    public static TheoryData<string, string> ContainerValues => new() { { "{}", "object" }, { "[]", "array" } };

    [Fact]
    public async Task An_optional_argument_of_the_wrong_kind_is_refused_and_omitted_or_null_is_fine()
    {
        await using var server = await Start();

        var wrong = Only(await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "AW-US-1", ["stage"] = "in-progress", ["parent"] = "yes" }));
        var omitted = await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "AW-US-1", ["stage"] = "in-progress" });
        var nulled = await server.CallAsync(ToolNames.GetContext, new() { ["item"] = "AW-US-1", ["stage"] = "in-progress", ["section"] = null });

        wrong.Target.ShouldBe("parent");
        wrong.Message.ShouldBe($"Argument 'parent' must be boolean, got string. {await ExpectedParameters(server, ToolNames.GetContext)}");
        Codes(omitted).ShouldNotContain("invalid-argument");
        Codes(nulled).ShouldNotContain("invalid-argument");
    }

    [Fact]
    public async Task A_nested_element_of_the_wrong_kind_fails_the_top_level_argument()
    {
        await using var server = await Start();

        var inArray = Only(await server.CallAsync(ToolNames.QueryWorkItems, new() { ["tags"] = new object[] { 1 } }));
        var inObject = Only(await server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, object> { ["type"] = 1 } }));

        inArray.Target.ShouldBe("tags");
        inArray.Message.ShouldStartWith("Argument 'tags[0]' must be string, got number.");
        inObject.Target.ShouldBe("fields");
        inObject.Message.ShouldStartWith("Argument 'fields.type' must be string, got number.");
    }

    [Fact]
    public async Task An_empty_required_string_is_present_and_typed_so_not_an_argument_failure()
    {
        await using var server = await Start();

        var result = await server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "" });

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
        var requests = _vault.Handler.Requests.Count;

        var first = Only(await server.CallAsync(ToolNames.GetWorkItem));
        var second = Only(await server.CallAsync(ToolNames.GetWorkItem));

        second.ShouldBe(first);
        _vault.Handler.Requests.Count.ShouldBe(requests);
    }

    [Fact]
    public async Task The_violation_has_exactly_code_message_and_target()
    {
        await using var server = await Start();

        var violation = TestServer.Json(await server.CallAsync(ToolNames.GetWorkItem)).GetProperty("violations")[0];

        violation.EnumerateObject().Select(p => p.Name).ShouldBe(["code", "message", "target"], ignoreOrder: true);
    }
}
