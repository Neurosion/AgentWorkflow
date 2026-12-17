using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// claim_next, submit and create_item over the MCP tools: `include` picks the reply parts beyond the always-sent keys, and an unknown
// part is refused before the flow runs. Each world is a fresh FileStateStore behind the engine seam.
public sealed class ReplyPartsCallTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Story = "S1";

    private const string Yaml = """
        roles: [dev]
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          notes: {type: string, contentMediaType: text/plain, title: Notes}
          summary: {type: string, contentMediaType: text/plain, title: Summary}

        types:
          story:
            root: {id-prefix: STORY-, id-width: 3}
            initial: backlog
            create:
              roles: dev
              output: {schema: create.json}
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  finish:
                    roles: dev
                    to: checked
                    if: {lease-claimed-by: true}
                    output: {schema: finish.json}
                    do: [lease-release]
              checked:
                actions:
                  close: {roles: dev, to: done}
              done: {}
        """;

    // Same options as the tool reply: web casing, nulls left out.
    private static readonly JsonSerializerOptions Reply = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static Dictionary<string, object?> Finished => new() { ["notes"] = "Done it.", ["summary"] = "Short." };

    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs)
            Directory.Delete(dir, recursive: true);
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class FixedActor(string id) : IActorContext
    {
        public Actor Actor { get; } = new(new ActorId(id), new RoleName("dev"));
    }

    private sealed record World(string Dir, FileStateStore Store, EngineWorld Engine)
    {
        public Task<TestServer> Start(string actor = "dev-1")
        {
            var config = new Dictionary<string, string?>
            {
                ["Workflows:default:Path"] = Path.Combine(Dir, "workflow.yaml"),
                ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
                ["CallLog:Enabled"] = "false",
            };
            return TestServer.StartAsync("dev", actor, replace: s => Engine.UseFor(s), config: config);
        }

        public async Task<ItemSnapshot> Stored(string id) => (await Store.Get(id, Ct))!;

        public async Task<int> Count() => (await Store.Find(new ItemFilter(), Ct)).Count;
    }

    // A fresh store holding story S1 at backlog.
    private async Task<World> NewWorld()
    {
        var dir = Directory.CreateTempSubdirectory("aw-reply-parts").FullName;
        _dirs.Add(dir);
        File.WriteAllText(Path.Combine(dir, "create.json"), """{"type":"object","required":["title"],"properties":{"title":{"type":"string"}},"additionalProperties":false}""");
        File.WriteAllText(Path.Combine(dir, "finish.json"), """{"type":"object","required":["notes","summary"],"additionalProperties":false,"properties":{"notes":{"type":"string"},"summary":{"type":"string"}}}""");
        File.WriteAllText(Path.Combine(dir, "workflow.yaml"), Yaml);
        var store = new FileStateStore(Path.Combine(dir, "items"));
        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(dir, "plans")), Path.Combine(dir, "workflow.yaml"), clock: new FixedClock(), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Message);
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "story", ["title"] = "A story" };
        (await store.Seed(new ItemSnapshot(Story, "backlog", fields, 0), Ct)).IsOk.ShouldBeTrue();
        var result = new World(dir, store, built.Value!);
        return result;
    }

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] args) => args.ToDictionary(a => a.Key, a => a.Value);

    private static async Task<JsonElement> Ok(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static async Task<JsonElement> Refused(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldBe(true);
        return TestServer.Json(result);
    }

    private static HashSet<string> Keys(JsonElement json) => [.. json.EnumerateObject().Select(p => p.Name)];

    private static JsonNode Node(JsonElement json) => JsonNode.Parse(json.GetRawText())!;

    // get_item's whole reply: state, parts, lease holder and history in one text.
    private static async Task<string> Whole(TestServer server, string id) =>
        (await Ok(server.CallAsync(ToolNames.GetItem, Args(("item", id), ("include", new[] { "parts", "lease", "history" }))))).GetRawText();

    private static void ShouldBeTheIncludeRefusal(JsonElement reply, string message)
    {
        var violation = reply.GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        violation.GetProperty("code").GetString().ShouldBe("invalid-argument");
        violation.GetProperty("target").GetString().ShouldBe("include");
        violation.GetProperty("message").GetString().ShouldBe(message);
    }

    // TC9
    [Fact]
    public async Task TC9_a_default_claim_reply_carries_the_claim_and_its_context_but_no_moves()
    {
        var world = await NewWorld();
        await using var server = await world.Start();

        var json = await Ok(server.CallAsync(ToolNames.ClaimNext));

        Keys(json).ShouldBe(["item", "type", "leaseExpires", "state", "context"], ignoreOrder: true);
        json.GetProperty("item").GetString().ShouldBe(Story);
        json.GetProperty("state").GetString().ShouldBe("working");
    }

    // TC10
    [Fact]
    public async Task TC10_a_claim_with_include_moves_carries_the_flows_moves()
    {
        var a = await NewWorld();
        var b = await NewWorld();
        await using var server = await a.Start();

        var json = await Ok(server.CallAsync(ToolNames.ClaimNext, Args(("include", new[] { "moves" }))));
        var flow = await new EngineClaimFlow(b.Engine.Service, b.Engine.Claims, new FixedActor("dev-1"), b.Engine.Reader, b.Engine.Reads).RunAsync(null, Ct);

        flow.IsOk.ShouldBeTrue(flow.Violation?.Message);
        var moves = Node(json.GetProperty("moves"));
        moves.AsArray().Count.ShouldBeGreaterThan(0);
        var expected = ToolReply.Pruned(new JsonObject { ["moves"] = JsonSerializer.SerializeToNode(flow.Value!.Moves, Reply) }, new HashSet<string>())!["moves"];
        JsonNode.DeepEquals(moves, expected).ShouldBeTrue(moves.ToJsonString());
    }

    // TC11
    [Fact]
    public async Task TC11_a_default_submit_reply_carries_the_new_state_and_neither_moves_nor_empty_warnings()
    {
        var world = await NewWorld();
        await using var server = await world.Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext));

        var json = await Ok(server.CallAsync(ToolNames.Submit, Args(("item", Story), ("output", Finished))));

        json.GetProperty("state").GetString().ShouldBe("checked");
        json.TryGetProperty("warnings", out _).ShouldBeFalse();
        json.TryGetProperty("moves", out _).ShouldBeFalse();
    }

    // TC12
    [Fact]
    public async Task TC12_a_submit_with_include_moves_carries_the_flows_moves()
    {
        var a = await NewWorld();
        var b = await NewWorld();
        await using var server = await a.Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext));
        var actor = new FixedActor("dev-1");
        (await new EngineClaimFlow(b.Engine.Service, b.Engine.Claims, actor, b.Engine.Reader, b.Engine.Reads).RunAsync(null, Ct)).IsOk.ShouldBeTrue();
        var output = JsonSerializer.SerializeToElement(Finished);

        var json = await Ok(server.CallAsync(ToolNames.Submit, Args(("item", Story), ("output", Finished), ("include", new[] { "moves" }))));
        var flow = await new EngineSubmitFlow(b.Engine.Service, b.Engine.Claims, actor, b.Engine.Reader).RunAsync(Story, output, null, false, Ct);

        flow.IsOk.ShouldBeTrue(flow.Violation?.Message);
        var moves = Node(json.GetProperty("moves"));
        moves.AsArray().Count.ShouldBeGreaterThan(0);
        var expected = ToolReply.Pruned(new JsonObject { ["moves"] = JsonSerializer.SerializeToNode(flow.Value!.Moves, Reply) }, new HashSet<string>())!["moves"];
        JsonNode.DeepEquals(moves, expected).ShouldBeTrue(moves.ToJsonString());
    }

    // TC13
    [Fact]
    public async Task TC13_a_refused_submit_is_the_same_error_whatever_include_says_and_writes_nothing()
    {
        var replies = new List<string>();
        foreach (var include in new[] { null, Array.Empty<string>(), ["moves"] })
        {
            var world = await NewWorld();
            await using var server = await world.Start();
            await Ok(server.CallAsync(ToolNames.ClaimNext));
            var before = await Whole(server, Story);
            var token = (await world.Stored(Story)).Token;

            var reply = await Refused(server.CallAsync(ToolNames.Submit, Args(("item", Story), ("output", new Dictionary<string, object?>()), ("include", include))));

            var message = reply.GetProperty("violations").EnumerateArray().ShouldHaveSingleItem().GetProperty("message").GetString()!;
            message.ShouldContain("notes");
            message.ShouldContain("summary");
            (await world.Stored(Story)).Token.ShouldBe(token);
            (await Whole(server, Story)).ShouldBe(before);
            replies.Add(reply.GetRawText());
        }

        replies.Distinct().ShouldHaveSingleItem();
    }

    // TC14
    [Fact]
    public async Task TC14_an_unknown_part_is_refused_on_each_call_and_writes_nothing()
    {
        var world = await NewWorld();
        await world.Store.Seed(new ItemSnapshot("S2", "backlog", new Dictionary<string, object?> { [HierarchyFields.Type] = "story", ["title"] = "Two" }, 0), Ct);
        await using var server = await world.Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext, Args(("item", "S2"))));
        var backlog = (await world.Stored(Story)).Token;
        var claimed = await Whole(server, "S2");
        var count = await world.Count();
        var bogus = new[] { "bogus" };

        var claim = await Refused(server.CallAsync(ToolNames.ClaimNext, Args(("item", Story), ("include", bogus))));
        var submit = await Refused(server.CallAsync(ToolNames.Submit, Args(("item", "S2"), ("output", Finished), ("include", bogus))));
        var create = await Refused(server.CallAsync(ToolNames.CreateItem, Args(("type", "story"), ("output", new { title = "New" }), ("include", bogus))));

        ShouldBeTheIncludeRefusal(claim, "Unknown reply part 'bogus' for claim_next; valid: moves");
        ShouldBeTheIncludeRefusal(submit, "Unknown reply part 'bogus' for submit; valid: moves");
        ShouldBeTheIncludeRefusal(create, "Unknown reply part 'bogus' for create_item; valid: none");
        var story = await world.Stored(Story);
        story.State.ShouldBe("backlog");
        story.Token.ShouldBe(backlog);
        (await Whole(server, "S2")).ShouldBe(claimed);
        (await world.Count()).ShouldBe(count);
    }

    [Fact]
    public async Task A_null_include_element_is_refused_as_invalid_argument_not_internal_error()
    {
        var world = await NewWorld();
        await using var server = await world.Start();

        var reply = await Refused(server.CallAsync(ToolNames.ClaimNext, Args(("item", Story), ("include", new string?[] { null }))));

        ShouldBeTheIncludeRefusal(reply, "Reply part in include must be a string, got null, for claim_next");
    }

    // TC15: an unknown part is checked before the flow, so the guard reasons never appear.
    [Fact]
    public async Task TC15_an_unknown_part_wins_over_a_submit_that_would_be_refused()
    {
        var world = await NewWorld();
        await using var server = await world.Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext));
        var before = await Whole(server, Story);

        var reply = await Refused(server.CallAsync(ToolNames.Submit, Args(("item", Story), ("output", new Dictionary<string, object?>()), ("include", new[] { "bogus" }))));

        ShouldBeTheIncludeRefusal(reply, "Unknown reply part 'bogus' for submit; valid: moves");
        (await Whole(server, Story)).ShouldBe(before);
    }

    // TC16
    [Fact]
    public async Task TC16_a_create_reply_is_its_id_type_and_state_with_or_without_an_empty_include()
    {
        var world = await NewWorld();
        await using var server = await world.Start();

        var plain = await Ok(server.CallAsync(ToolNames.CreateItem, Args(("type", "story"), ("output", new { title = "One" }))));
        var empty = await Ok(server.CallAsync(ToolNames.CreateItem, Args(("type", "story"), ("output", new { title = "Two" }), ("include", Array.Empty<string>()))));

        Keys(plain).ShouldBe(["id", "type", "state"], ignoreOrder: true);
        Keys(empty).ShouldBe(["id", "type", "state"], ignoreOrder: true);
        (await world.Stored(plain.GetProperty("id").GetString()!)).State.ShouldBe("backlog");
        (await world.Stored(empty.GetProperty("id").GetString()!)).State.ShouldBe("backlog");
    }

    // TC17: a dry run lists no moves, asked for or not.
    [Fact]
    public async Task TC17_a_dry_run_reply_has_no_moves_even_when_asked_and_writes_nothing()
    {
        var world = await NewWorld();
        await using var server = await world.Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext));
        var before = await Whole(server, Story);

        var asked = await Ok(server.CallAsync(ToolNames.Submit, Args(("item", Story), ("output", Finished), ("dryRun", true), ("include", new[] { "moves" }))));
        var plain = await Ok(server.CallAsync(ToolNames.Submit, Args(("item", Story), ("output", Finished), ("dryRun", true))));

        asked.GetProperty("dryRun").GetBoolean().ShouldBeTrue();
        asked.TryGetProperty("moves", out _).ShouldBeFalse();
        plain.TryGetProperty("moves", out _).ShouldBeFalse();
        (await Whole(server, Story)).ShouldBe(before);
    }

    // TC30: refused claims run beside a valid one; only the valid caller holds the lease.
    [Fact]
    public async Task TC30_parallel_claims_with_an_unknown_part_take_no_lease_beside_a_valid_claim()
    {
        var world = await NewWorld();
        await using var valid = await world.Start("dev-1");
        await using var second = await world.Start("dev-2");
        await using var third = await world.Start("dev-3");
        var bogus = Args(("item", Story), ("include", new[] { "bogus" }));

        var calls = await Task.WhenAll(
            second.CallAsync(ToolNames.ClaimNext, bogus),
            valid.CallAsync(ToolNames.ClaimNext, Args(("item", Story))),
            third.CallAsync(ToolNames.ClaimNext, bogus));

        ShouldBeTheIncludeRefusal(await Refused(Task.FromResult(calls[0])), "Unknown reply part 'bogus' for claim_next; valid: moves");
        ShouldBeTheIncludeRefusal(await Refused(Task.FromResult(calls[2])), "Unknown reply part 'bogus' for claim_next; valid: moves");
        (await Ok(Task.FromResult(calls[1]))).GetProperty("item").GetString().ShouldBe(Story);
        var lease = (await Ok(valid.CallAsync(ToolNames.GetItem, Args(("item", Story))))).GetProperty("lease");
        lease.GetProperty("holder").GetString().ShouldBe("dev-1");
        (await world.Count()).ShouldBe(1);
    }
}
