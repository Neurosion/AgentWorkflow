using AgentWorkflow.Application;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Mcp;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public async Task Exception_becomes_a_tool_error_without_stack_trace_or_internal_paths()
    {
        const string secret = "/home/james/vault/secret-token-123";
        var reader = Substitute.For<IWorkItemReader>();
        reader.Capabilities.Returns(new ProviderCapabilities([QueryTerm.OnField("parent", QueryFeature.Equality)]));
        reader.GetAsync(Arg.Any<WorkItemId>(), Arg.Any<CancellationToken>()).ThrowsAsync(new IOException($"Failed reading {secret}"));
        await using var server = await TestServer.StartAsync("dev", replace: s => s.AddSingleton(reader));

        var result = await server.CallAsync(ToolNames.GetWorkItem, new() { ["item"] = "AW-US-1" });

        result.IsError.ShouldBe(true);
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        text.ShouldNotContain(secret);
        text.ShouldNotContain(" at ");
        text.ShouldNotContain(nameof(IOException));
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString().ShouldBe(ToolResults.InternalError.Value);
    }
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
