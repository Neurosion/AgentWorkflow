using AgentWorkflow.Core.Contracts;
using System.Text.Json;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Stores.FileSystem;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Reading;

public class ToolResultsTests
{
    private static CallToolResult From<T>(Outcome<T> outcome) => ToolResults.From(ToolReply.From(outcome));

    public static TheoryData<string> Codes => [.. ViolationCode.WellKnown];

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_violation_code_maps_to_a_tool_error_carrying_it(string code)
    {
        var result = From(Outcome.Fail<string>(new Violation(code, "Because.", "STORY-001")));

        result.IsError.ShouldBe(true);
        var violation = TestServer.Json(result).GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        violation.GetProperty("code").GetString().ShouldBe(code);
        violation.GetProperty("message").GetString().ShouldBe("Because.");
        violation.GetProperty("target").GetString().ShouldBe("STORY-001");
    }

    [Fact]
    public void Every_violation_of_a_failure_is_reported() =>
        TestServer.Json(From(Outcome.Fail<string>(
                new Violation(ViolationCode.NotFound, "a", "x"), new Violation(ViolationCode.NotSupported, "b", "field:y"))))
            .GetProperty("violations").GetArrayLength().ShouldBe(2);

    [Fact]
    public void Success_is_the_serialized_value_and_not_an_error()
    {
        var result = From(Outcome.Ok(new { Id = "STORY-001" }));

        result.IsError.ShouldNotBe(true);
        TestServer.Json(result).GetProperty("id").GetString().ShouldBe("STORY-001");
    }

    // The payload travels once, as text every client reads; no structuredContent duplicate.
    [Fact]
    public void Success_carries_the_payload_once_as_text_and_no_structured_content()
    {
        var result = From(Outcome.Ok(new { Id = "STORY-001" }));

        result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text.ShouldBe("""{"id":"STORY-001"}""");
        result.StructuredContent.ShouldBeNull();
    }

    // List results keep the {items: [...]} wrapper existing callers read.
    [Fact]
    public void A_list_result_is_wrapped_in_an_items_object_in_the_text_content()
    {
        var result = From(Outcome.Ok<IReadOnlyList<string>>(["a", "b"]));

        result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text.ShouldBe("""{"items":["a","b"]}""");
        result.StructuredContent.ShouldBeNull();
    }

    // Error results keep their shape: one text block of violations, no structured content.
    [Fact]
    public void An_error_result_is_one_text_block_of_violations()
    {
        var result = From(Outcome.Fail<string>(new Violation(ViolationCode.NotFound, "a", "x")));

        result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContentBlock>().Text
            .ShouldBe("""{"violations":[{"code":"not-found","message":"a","target":"x"}]}""");
        result.StructuredContent.ShouldBeNull();
    }

    // The real file store until armed, then every read throws: the server starts, the call meets the failing store.
    internal sealed class FaultyStore(FileStateStore inner, Exception thrown, Action? onThrow = null) : IStateStore, IItemIndex
    {
        public bool Armed { get; set; }

        public Task<ItemSnapshot?> Get(string itemId, CancellationToken ct) => Armed ? Throw<ItemSnapshot?>() : inner.Get(itemId, ct);

        public Task<Outcome<ItemSnapshot>> Apply(string itemId, long expectedToken, IReadOnlyList<WriteOp> ops, CancellationToken ct) =>
            Armed ? Throw<Outcome<ItemSnapshot>>() : inner.Apply(itemId, expectedToken, ops, ct);

        public Task<IReadOnlyList<ItemSnapshot>> Find(ItemFilter filter, CancellationToken ct = default) =>
            Armed ? Throw<IReadOnlyList<ItemSnapshot>>() : inner.Find(filter, ct);

        private Task<T> Throw<T>()
        {
            onThrow?.Invoke();
            throw thrown;
        }
    }

    internal static async Task<(TestServer Server, FaultyStore Store)> StartFaulty(Exception thrown, string? token = null, Action<IServiceCollection>? more = null, Action? onThrow = null, string role = "dev")
    {
        var dir = Directory.CreateTempSubdirectory("aw-faulty").FullName;
        var store = new FaultyStore(new FileStateStore(dir), thrown, onThrow);
        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(dir, "plans")), Path.Combine(TestFixtures.Dir, "server-engine.yaml"), workflowId: "default");
        var server = await TestServer.StartAsync(role, replace: s => { built.Value!.UseFor(s); more?.Invoke(s); });
        store.Armed = true;
        return (server, store);
    }

    private static async Task<(string Code, string Message)> InternalFailure(Exception thrown)
    {
        var (server, _) = await StartFaulty(thrown);
        await using var _ = server;

        var result = await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001" });

        result.IsError.ShouldBe(true);
        var violation = TestServer.Json(result).GetProperty("violations").EnumerateArray().Single();
        violation.EnumerateObject().Select(p => p.Name).ShouldBe(["code", "message"], ignoreOrder: true);
        return (violation.GetProperty("code").GetString()!, violation.GetProperty("message").GetString()!);
    }

    // The agent can act on the exception's message; the stack trace and exception type stay out of the result.
    [Fact]
    public async Task An_unexpected_failure_reports_its_message_and_no_stack_or_type()
    {
        var (code, message) = await InternalFailure(new IOException("Failed reading /home/user/vault/boom"));

        code.ShouldBe(ToolReply.InternalError);
        message.ShouldBe("Unexpected failure: Failed reading /home/user/vault/boom");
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
        var (server, _) = await StartFaulty(new IOException($"denied for {token}"));
        await using var _ = server;

        var result = await server.Client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = ToolNames.GetItem,
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["item"] = JsonSerializer.SerializeToElement("STORY-001"),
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
        var result = ToolResults.From(ToolReply.Internal(new InvalidOperationException(""), token: null));

        TestServer.Json(result).GetProperty("violations")[0].GetProperty("message").GetString()
            .ShouldBe("Unexpected failure: InvalidOperationException");
    }

    [Fact]
    public async Task The_stack_trace_is_logged_not_returned()
    {
        var (server, _) = await StartFaulty(new IOException("boom"), more: s => s.AddFakeLogging());
        await using var _ = server;

        var result = await server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001" });

        result.Content.OfType<TextContentBlock>().Single().Text.ShouldNotContain(nameof(FaultyStore.Get));
        var entry = server.Services.GetRequiredService<FakeLogCollector>().GetSnapshot()
            .Where(r => r.Level == LogLevel.Error).ShouldHaveSingleItem();
        entry.Exception.ShouldBeOfType<IOException>().StackTrace!.ShouldContain(nameof(FaultyStore.Get));
    }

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
    [InlineData("part-not-readable")]
    public void Existing_codes_keep_their_wire_values(string wire) =>
        ViolationCode.WellKnown.ShouldContain(wire);

    [Fact]
    public void The_internal_error_code_keeps_its_wire_value() => ToolReply.InternalError.ShouldBe("internal-error");
}
