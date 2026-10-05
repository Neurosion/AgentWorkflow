using System.Text.Json;
using AgentWorkflow.Application;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Mcp;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// TP-86
public class ToolResultsTests
{
    public static TheoryData<string> Codes => [.. ViolationCode.WellKnown.Select(c => c.Value)];

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_violation_code_maps_to_a_tool_error_carrying_it(string code)
    {
        var result = ToolResults.From(Outcome.Fail<string>(new Violation(new ViolationCode(code), "Because.", "AW-US-1")));

        result.IsError.ShouldBe(true);
        var violation = TestServer.Json(result).GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        violation.GetProperty("code").GetString().ShouldBe(code);
        violation.GetProperty("message").GetString().ShouldBe("Because.");
        violation.GetProperty("target").GetString().ShouldBe("AW-US-1");
    }

    [Fact]
    public void Every_violation_of_a_failure_is_reported() =>
        TestServer.Json(ToolResults.From(Outcome.Fail<string>(
                new Violation(ViolationCode.NotFound, "a", "x"), new Violation(ViolationCode.NotSupported, "b", "field:y"))))
            .GetProperty("violations").GetArrayLength().ShouldBe(2);

    [Fact]
    public void Success_is_the_serialized_value_and_not_an_error()
    {
        var result = ToolResults.From(Outcome.Ok(new { Id = "AW-US-1" }));

        result.IsError.ShouldNotBe(true);
        TestServer.Json(result).GetProperty("id").GetString().ShouldBe("AW-US-1");
    }

    // MCP structuredContent must be a JSON object; a bare array is rejected by clients.
    [Fact]
    public void A_list_result_is_wrapped_in_an_items_object_in_both_content_and_structured_content()
    {
        var result = ToolResults.From(Outcome.Ok<IReadOnlyList<string>>(["a", "b"]));

        result.StructuredContent!.Value.GetProperty("items").GetArrayLength().ShouldBe(2);
        TestServer.Json(result).GetProperty("items").GetArrayLength().ShouldBe(2);
    }

    private static IWorkItemReader ReaderThrowing(Exception exception)
    {
        var reader = Substitute.For<IWorkItemReader>();
        reader.Capabilities.Returns(new ProviderCapabilities([QueryTerm.OnField("parent", QueryFeature.Equality)]));
        reader.GetAsync(Arg.Any<WorkItemId>(), Arg.Any<CancellationToken>()).ThrowsAsync(exception);
        return reader;
    }

    private static async Task<(string Code, string Message)> InternalFailure(Exception thrown)
    {
        await using var server = await TestServer.StartAsync("dev", replace: s => s.AddSingleton(ReaderThrowing(thrown)));

        var result = await server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1" });

        result.IsError.ShouldBe(true);
        var violation = TestServer.Json(result).GetProperty("violations").EnumerateArray().Single();
        violation.EnumerateObject().Select(p => p.Name).ShouldBe(["code", "message"], ignoreOrder: true);
        return (violation.GetProperty("code").GetString()!, violation.GetProperty("message").GetString()!);
    }

    // The agent can act on the exception's message; the stack trace and exception type stay out of the result.
    [Fact]
    public async Task An_unexpected_failure_reports_its_message_and_no_stack_or_type()
    {
        var (code, message) = await InternalFailure(new IOException("Failed reading /home/james/vault/boom"));

        code.ShouldBe(ToolResults.InternalError.Value);
        message.ShouldBe("Unexpected failure: Failed reading /home/james/vault/boom");
        message.ShouldNotContain(" at ");
        message.ShouldNotContain(nameof(IOException));
    }

    [Fact]
    public async Task A_nested_failure_reports_only_the_outer_message()
    {
        var (_, message) = await InternalFailure(new InvalidOperationException("outer", new IOException("inner-detail")));

        message.ShouldBe("Unexpected failure: outer");
    }

    [Fact]
    public async Task The_call_token_is_redacted_from_an_unexpected_failure_message()
    {
        var token = TestTokens.Mint("default", "dev", "actor-1");
        await using var server = await TestServer.StartAsync("dev", replace: s => s.AddSingleton(ReaderThrowing(new IOException($"denied for {token}"))));

        var result = await server.Client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = ToolNames.GetWorkItem,
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["item"] = JsonSerializer.SerializeToElement("AW-US-1"),
                    ["token"] = JsonSerializer.SerializeToElement(token),
                },
            },
            TestContext.Current.CancellationToken);

        result.Content.OfType<TextContentBlock>().Single().Text.ShouldNotContain(token);
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("message").GetString().ShouldBe("Unexpected failure: denied for [token]");
    }

    [Fact]
    public void An_exception_with_a_blank_message_still_says_what_failed()
    {
        var result = ToolResults.Internal(new InvalidOperationException(""), token: null);

        TestServer.Json(result).GetProperty("violations")[0].GetProperty("message").GetString()
            .ShouldBe("Unexpected failure: InvalidOperationException");
    }

    [Fact]
    public async Task The_stack_trace_is_logged_not_returned()
    {
        var reader = ReaderThrowing(new IOException("never thrown"));
        reader.When(r => r.GetAsync(Arg.Any<WorkItemId>(), Arg.Any<CancellationToken>())).Do(_ => ThrowFromTheStore());
        await using var server = await TestServer.StartAsync("dev", replace: s => s.AddSingleton(reader).AddFakeLogging());

        var result = await server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1" });

        result.Content.OfType<TextContentBlock>().Single().Text.ShouldNotContain(nameof(ThrowFromTheStore));
        var entry = server.Services.GetRequiredService<FakeLogCollector>().GetSnapshot()
            .Where(r => r.Level == LogLevel.Error).ShouldHaveSingleItem();
        entry.Exception.ShouldBeOfType<IOException>().StackTrace!.ShouldContain(nameof(ThrowFromTheStore));
    }

    private static void ThrowFromTheStore() => throw new IOException("boom");

    // Wire values are the contract agents read; renaming one is a breaking change.
    [Theory]
    [InlineData("not-found")]
    [InlineData("not-supported")]
    [InlineData("precondition-failed")]
    [InlineData("rejected")]
    [InlineData("illegal-transition")]
    [InlineData("role-denied")]
    [InlineData("lease-held")]
    [InlineData("guard-failed")]
    [InlineData("out-of-scope")]
    [InlineData("no-ready-task")]
    [InlineData("store-unavailable")]
    [InlineData("section-not-readable")]
    public void Existing_codes_keep_their_wire_values(string wire) =>
        ViolationCode.WellKnown.Select(c => c.Value).ShouldContain(wire);

    [Fact]
    public void The_internal_error_code_keeps_its_wire_value() => ToolResults.InternalError.Value.ShouldBe("internal-error");

    // Store down: a distinct, actionable code; the address, key and exception text stay in the server log.
    [Fact]
    public async Task Store_unavailable_is_its_own_code_and_leaks_nothing_but_logs_the_cause()
    {
        const string cause = "Connection refused https://127.0.0.1:27124/vault/notes/AW-US-1.md key=test-key";
        var reader = Substitute.For<IWorkItemReader>();
        reader.Capabilities.Returns(new ProviderCapabilities([QueryTerm.OnField("parent", QueryFeature.Equality)]));
        reader.GetAsync(Arg.Any<WorkItemId>(), Arg.Any<CancellationToken>()).ThrowsAsync(new StoreUnavailableException(new HttpRequestException(cause)));
        await using var server = await TestServer.StartAsync("dev", replace: s => s.AddSingleton(reader).AddFakeLogging());

        var result = await server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1" });

        result.IsError.ShouldBe(true);
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        text.ShouldNotContain("127.0.0.1");
        text.ShouldNotContain("test-key");
        text.ShouldNotContain(nameof(HttpRequestException));
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe(ViolationCode.StoreUnavailable.Value);
        server.Services.GetRequiredService<FakeLogCollector>().GetSnapshot()
            .ShouldContain(r => r.Exception is StoreUnavailableException && r.Exception.InnerException!.Message == cause);
    }
}
