using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;

public class ObsidianClientTests
{
    private const string DocumentMap = "application/vnd.olrapi.document-map+json";
    private static readonly WorkItemId Item = new("AGENTWF-US-001");
    private static readonly ConcurrencyToken Token = new("v1");

    private readonly ObsidianOptions _options = new()
    {
        BaseAddress = new Uri("https://obsidian.test:27124/"),
        ApiKey = "secret",
        NotesFolder = "work items",
        Timeout = TimeSpan.FromSeconds(5),
    };

    private readonly FakeTimeProvider _time = new();

    private ObsidianClient Client(FakeObsidianHandler handler)
    {
        var monitor = Substitute.For<IOptionsMonitor<ObsidianOptions>>();
        monitor.CurrentValue.Returns(_ => _options);
        return new ObsidianClient(new HttpClient(handler), monitor, _time, new TempNoteSweeper(monitor, _time, NullLogger<TempNoteSweeper>.Instance), NullLogger<ObsidianClient>.Instance);
    }

    private static PatchInstruction StatusReplace() =>
        PatchInstruction.Frontmatter("status", PatchOperation.Replace, JsonValue.Create("in-review"));

    [Fact]
    public async Task Version_comes_from_document_map()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK, """{"version":"abc123","headings":{},"blocks":[],"frontmatterFields":["status"]}""", DocumentMap);

        var outcome = await Client(handler).GetVersionAsync(Item, TestContext.Current.CancellationToken);

        outcome.ShouldBe(Outcome.Ok(new ConcurrencyToken("abc123")));
        var request = handler.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Get);
        request.Uri.AbsoluteUri.ShouldBe("https://obsidian.test:27124/vault/work%20items/AGENTWF-US-001.md");
        request.Headers["Accept"].ShouldBe(DocumentMap);
        request.Headers["Authorization"].ShouldBe("Bearer secret");
    }

    [Fact]
    public async Task Version_of_missing_note_is_not_found()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.NotFound, """{"errorCode":40400,"message":"Not found"}""");

        var outcome = await Client(handler).GetVersionAsync(Item, TestContext.Current.CancellationToken);

        outcome.ShouldBeOfType<Outcome<ConcurrencyToken>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotFound);
    }

    [Theory]
    [InlineData("""{"headings":{}}""")]
    [InlineData("""{"version":""}""")]
    public async Task Document_map_without_version_is_a_fault(string body)
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK, body, DocumentMap);

        await Should.ThrowAsync<InvalidOperationException>(() => Client(handler).GetVersionAsync(Item, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Note_is_fetched_as_markdown()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK, "---\nstatus: backlog\n---\n# Title\n", "text/markdown");

        var outcome = await Client(handler).GetNoteAsync(Item, TestContext.Current.CancellationToken);

        outcome.ShouldBe(Outcome.Ok("---\nstatus: backlog\n---\n# Title\n"));
        var request = handler.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Get);
        request.Uri.AbsoluteUri.ShouldBe("https://obsidian.test:27124/vault/work%20items/AGENTWF-US-001.md");
        request.Headers["Accept"].ShouldBe("text/markdown");
        request.Headers["Authorization"].ShouldBe("Bearer secret");
    }

    [Fact]
    public async Task Missing_note_is_not_found()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.NotFound, """{"errorCode":40400,"message":"Not found"}""");

        var outcome = await Client(handler).GetNoteAsync(Item, TestContext.Current.CancellationToken);

        var violation = outcome.ShouldBeOfType<Outcome<string>.Failed>().Violations.ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.NotFound);
        violation.Target.ShouldBe(Item.Value);
    }

    [Fact]
    public async Task Patch_sends_json_instruction_with_if_match()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK, "patched", "text/markdown");

        var outcome = await Client(handler).PatchAsync(Item, StatusReplace(), Token, TestContext.Current.CancellationToken);

        outcome.ShouldBe(Outcome.Ok("patched"));
        var request = handler.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Patch);
        request.Uri.AbsoluteUri.ShouldBe("https://obsidian.test:27124/vault/work%20items/AGENTWF-US-001.md");
        request.ContentType.ShouldBe("application/json");
        request.Headers["Authorization"].ShouldBe("Bearer secret");
        request.Headers.ContainsKey("Markdown-Patch-Version").ShouldBeFalse();
        var body = JsonNode.Parse(request.Body)!.AsObject();
        ((string?)body["targetType"]).ShouldBe("frontmatter");
        ((string?)body["target"]).ShouldBe("status");
        ((string?)body["operation"]).ShouldBe("replace");
        ((string?)body["ifMatch"]).ShouldBe("v1");
    }

    [Fact]
    public async Task Heading_target_carries_markdown_content()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK);
        var instruction = PatchInstruction.Heading(["Flags"], PatchOperation.Append, "- **F-21** text");

        await Client(handler).PatchAsync(Item, instruction, Token, TestContext.Current.CancellationToken);

        var body = JsonNode.Parse(handler.Requests.Single().Body)!.AsObject();
        ((string?)body["targetType"]).ShouldBe("heading");
        body["target"]!.AsArray().Select(n => (string?)n).ShouldBe(["Flags"]);
        ((string?)body["operation"]).ShouldBe("append");
        ((string?)body["content"]).ShouldBe("- **F-21** text");
        body.ContainsKey("value").ShouldBeFalse();
    }

    [Fact]
    public async Task Frontmatter_target_carries_json_value()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK);
        var lease = new JsonObject { ["owner"] = "dev-1", ["expires"] = "2026-09-25T12:00:00+00:00" };
        var instruction = PatchInstruction.Frontmatter("lease", PatchOperation.Replace, lease, createTargetIfMissing: true);

        await Client(handler).PatchAsync(Item, instruction, Token, TestContext.Current.CancellationToken);

        var body = JsonNode.Parse(handler.Requests.Single().Body)!.AsObject();
        JsonNode.DeepEquals(body["value"], lease).ShouldBeTrue();
        ((bool?)body["createTargetIfMissing"]).ShouldBe(true);
        body.ContainsKey("content").ShouldBeFalse();
    }

    [Fact]
    public async Task Frontmatter_null_value_is_sent_as_json_null()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK);

        await Client(handler).PatchAsync(Item, PatchInstruction.Frontmatter("lease", PatchOperation.Replace, null), Token, TestContext.Current.CancellationToken);

        var body = JsonNode.Parse(handler.Requests.Single().Body)!.AsObject();
        body.ContainsKey("value").ShouldBeTrue();
        body["value"].ShouldBeNull();
    }

    [Fact]
    public async Task Stale_token_is_precondition_failed_without_retry()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.PreconditionFailed, """{"errorCode":41200,"message":"stale"}""");

        var outcome = await Client(handler).PatchAsync(Item, StatusReplace(), Token, TestContext.Current.CancellationToken);

        var violation = outcome.ShouldBeOfType<Outcome<string>.Failed>().Violations.ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.PreconditionFailed);
        violation.Target.ShouldBe(Item.Value);
        handler.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Patch_of_missing_note_is_not_found()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.NotFound);

        var outcome = await Client(handler).PatchAsync(Item, StatusReplace(), Token, TestContext.Current.CancellationToken);

        outcome.ShouldBeOfType<Outcome<string>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.NotFound);
    }

    [Fact]
    public async Task Search_posts_json_logic_and_returns_hits()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK, """[{"filename":"work items/A.md","result":true},{"filename":"work items/B.md","result":{"x":1}}]""");
        var query = JsonNode.Parse("""{"==":[{"var":"frontmatter.status"},"backlog"]}""")!;

        var hits = await Client(handler).SearchAsync(query, TestContext.Current.CancellationToken);

        hits.Select(h => h.Filename).ShouldBe(["work items/A.md", "work items/B.md"]);
        hits[1].Result.GetProperty("x").GetInt32().ShouldBe(1);
        var request = handler.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Post);
        request.Uri.AbsoluteUri.ShouldBe("https://obsidian.test:27124/search/");
        request.ContentType.ShouldBe("application/vnd.olrapi.jsonlogic+json");
        JsonNode.DeepEquals(JsonNode.Parse(request.Body), query).ShouldBeTrue();
    }

    // One note's frontmatter must not fail the whole search: its hit keeps its filename, only the result is unreadable.
    [Theory]
    [InlineData(65, 0)]
    [InlineData(1_000, 1)]
    [InlineData(20_000, 2)]
    [InlineData(100_000, 3)]
    public async Task Search_hit_nested_past_the_limit_is_unreadable_and_the_rest_are_kept(int depth, int seed)
    {
        var body = $$"""[{"filename":"a.md","result":"[[X]]"},{"filename":"deep.md","result":{{DeepJson.Nested(depth, seed)}}},{"filename":"b.md","result":["[[Y]]"]}]""";
        var handler = new FakeObsidianHandler(HttpStatusCode.OK, body);

        var hits = await Client(handler).SearchAsync(new JsonObject(), TestContext.Current.CancellationToken);

        hits.Select(h => (h.Filename, h.IsReadable)).ShouldBe([("a.md", true), ("deep.md", false), ("b.md", true)]);
        hits[0].Result.GetString().ShouldBe("[[X]]");
        hits[2].Result[0].GetString().ShouldBe("[[Y]]");
        hits[1].Strings.ShouldBe(["[[AW-US-1]]"]);
        hits[0].Strings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Search_hit_nested_within_the_limit_is_readable()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK, $$"""[{"filename":"a.md","result":{{DeepJson.Nested(32)}}}]""");

        var hits = await Client(handler).SearchAsync(new JsonObject(), TestContext.Current.CancellationToken);

        hits.ShouldHaveSingleItem().IsReadable.ShouldBeTrue();
    }

    public static TheoryData<string> Operations => ["get", "note", "patch", "search"];

    private Task Invoke(ObsidianClient client, string operation) => operation switch
    {
        "get" => client.GetVersionAsync(Item, TestContext.Current.CancellationToken),
        "note" => client.GetNoteAsync(Item, TestContext.Current.CancellationToken),
        "patch" => client.PatchAsync(Item, StatusReplace(), Token, TestContext.Current.CancellationToken),
        _ => client.SearchAsync(new JsonObject(), TestContext.Current.CancellationToken),
    };

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Server_error_is_a_fault_not_an_outcome(string operation)
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.InternalServerError);

        await Should.ThrowAsync<HttpRequestException>(() => Invoke(Client(handler), operation));
        handler.Requests.Count.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Timeout_is_a_fault(string operation)
    {
        var handler = new FakeObsidianHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return FakeObsidianHandler.Response(HttpStatusCode.OK);
        });

        var call = Invoke(Client(handler), operation);
        _time.Advance(_options.Timeout);

        await Should.ThrowAsync<TimeoutException>(() => call);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_timeout()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeObsidianHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return FakeObsidianHandler.Response(HttpStatusCode.OK);
        });

        var call = Client(handler).GetVersionAsync(Item, cts.Token);
        await cts.CancelAsync();

        var thrown = await Should.ThrowAsync<OperationCanceledException>(() => call);
        thrown.ShouldNotBeOfType<TimeoutException>();
    }

    [Theory]
    [InlineData("../AGENTWF-US-001")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("/etc/passwd")]
    [InlineData("\\\\server\\share")]
    [InlineData("C:x")]
    [InlineData("a\0b")]
    public async Task Unsafe_item_id_is_rejected_before_any_request(string id)
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK);
        var client = Client(handler);

        var get = await client.GetVersionAsync(new WorkItemId(id), TestContext.Current.CancellationToken);
        var note = await client.GetNoteAsync(new WorkItemId(id), TestContext.Current.CancellationToken);
        var patch = await client.PatchAsync(new WorkItemId(id), StatusReplace(), Token, TestContext.Current.CancellationToken);

        note.ShouldBeOfType<Outcome<string>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
        get.ShouldBeOfType<Outcome<ConcurrencyToken>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
        patch.ShouldBeOfType<Outcome<string>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Spaces_and_unicode_are_url_encoded()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK, """{"version":"v"}""", DocumentMap);

        await Client(handler).GetVersionAsync(new WorkItemId("Ünï item #1?"), TestContext.Current.CancellationToken);

        handler.Requests.Single().Uri.AbsoluteUri
            .ShouldBe("https://obsidian.test:27124/vault/work%20items/%C3%9Cn%C3%AF%20item%20%231%3F.md");
    }

    [Fact]
    public async Task Options_changes_apply_to_the_next_request()
    {
        var handler = new FakeObsidianHandler(HttpStatusCode.OK, """{"version":"v"}""", DocumentMap);
        var client = Client(handler);

        await client.GetVersionAsync(Item, TestContext.Current.CancellationToken);
        _options.BaseAddress = new Uri("https://other.test/");
        _options.NotesFolder = "";
        await client.GetVersionAsync(Item, TestContext.Current.CancellationToken);

        handler.Requests[1].Uri.AbsoluteUri.ShouldBe("https://other.test/vault/AGENTWF-US-001.md");
    }
}
