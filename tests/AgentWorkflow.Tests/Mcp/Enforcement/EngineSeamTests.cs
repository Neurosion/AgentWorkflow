using System.Text.Json;
using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Security;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// claim_next and submit through the MCP tools with the engine behind the seam: a workflow file, a FileStateStore.
// Arguments, view shapes and error results are the tools' wire contract.
public sealed class EngineSeamTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-engine-seam").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private const string Yaml = """
        roles: [dev]
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          summary: {type: string, contentMediaType: text/plain, title: Summary}
          notes: {type: string, contentMediaType: text/plain, title: Notes}

        types:
          story:
            initial: open
            states:
              open:
                actions:
                  plan:
                    roles: dev
                    to: planned
                    if: {fields-present: [items]}
                    output: {schema: plan.json, children: {items: {types: [task]}}}
              planned:
                actions:
                  report-issue:
                    roles: dev
                    output: {schema: report.json, children: {items: {types: [flag]}}}
                  archive: {roles: dev, to: archived}
              archived: {}
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  finish:
                    roles: dev
                    to: done
                    if: {lease-claimed-by: true}
                    output: {schema: finish.json}
                    do: [lease-release]
              done: {}
          flag:
            initial: open
            states:
              open: {}
        """;

    public EngineSeamTests()
    {
        File.WriteAllText(Path.Combine(_dir, "plan.json"), """{"type":"object","required":["items"],"additionalProperties":false,"properties":{"items":{},"summary":{"type":"string"}}}""");
        File.WriteAllText(Path.Combine(_dir, "finish.json"), """{"type":"object","required":["notes"],"additionalProperties":false,"properties":{"notes":{"type":"string"}}}""");
        File.WriteAllText(Path.Combine(_dir, "report.json"), """{"type":"object","required":["items"],"additionalProperties":false,"properties":{"items":{}}}""");
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task Seed(string id, string state, string type, string? parent = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    private Task<TestServer> Start(string actor = "dev-1")
    {
        var config = new Dictionary<string, string?>
        {
            ["Workflows:default:Path"] = Path.Combine(_dir, "workflow.yaml"),
            ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
            ["CallLog:Enabled"] = "false",
        };
        return TestServer.StartAsync("dev", actor, replace: s => _world.UseFor(s), config: config);
    }

    private static async Task<JsonElement> Ok(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static async Task<string> ErrorCode(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldBe(true);
        return TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString()!;
    }

    // ItemSnapshot compares its field dictionary by reference; state and token say whether anything was written.
    private static void Unchanged(ItemSnapshot now, ItemSnapshot before)
    {
        now.State.ShouldBe(before.State);
        now.Token.ShouldBe(before.Token);
    }

    private async Task<ItemSnapshot> Stored(string id) => (await _store.Get(id, Ct))!;

    [Fact]
    public async Task Claim_returns_state_move_shapes_and_context_over_the_tool()
    {
        await Seed("S", "planned", "story");
        await Seed("T1", "backlog", "task", "S");
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.ClaimNext, new() { ["include"] = new[] { "moves" } }));

        json.GetProperty("item").GetString().ShouldBe("T1");
        json.GetProperty("parent").GetString().ShouldBe("S");
        json.GetProperty("state").GetString().ShouldBe("working");
        json.GetProperty("leaseExpires").GetDateTimeOffset().ShouldBeGreaterThan(DateTimeOffset.UtcNow);
        var finish = json.GetProperty("moves").EnumerateArray().Single(m => m.GetProperty("trigger").GetString() == "finish");
        finish.GetProperty("to").GetString().ShouldBe("done");
        finish.GetProperty("requires").GetProperty("shape").GetString().ShouldNotBeNullOrWhiteSpace();
        var bind = finish.GetProperty("requires").GetProperty("binds")[0];
        bind.GetProperty("property").GetString().ShouldBe("notes");
        bind.GetProperty("part").GetString().ShouldBe("notes");
        bind.GetProperty("mode").GetString().ShouldBe("replace");
        json.GetProperty("context").TryGetProperty("parts", out _).ShouldBeFalse();
        json.GetProperty("context").GetProperty("stage").GetString().ShouldBe("working");
        (await Stored("T1")).Fields[LeaseFields.ClaimedBy].ShouldBe("dev-1");
    }

    [Fact]
    public async Task Two_agents_claim_two_siblings_and_the_parent_is_untouched()
    {
        await Seed("S", "planned", "story");
        await Seed("T1", "backlog", "task", "S");
        await Seed("T2", "backlog", "task", "S");
        var parent = await Stored("S");
        await using var first = await Start("dev-1");
        await using var second = await Start("dev-2");

        var claims = new[] { await Ok(first.CallAsync(ToolNames.ClaimNext)), await Ok(second.CallAsync(ToolNames.ClaimNext)) };

        claims.Select(c => c.GetProperty("item").GetString()).ShouldBe(["T1", "T2"]);
        (await Stored("T1")).Fields[LeaseFields.ClaimedBy].ShouldBe("dev-1");
        (await Stored("T2")).Fields[LeaseFields.ClaimedBy].ShouldBe("dev-2");
        Unchanged(await Stored("S"), parent);
    }

    [Fact]
    public async Task Claim_with_an_item_leases_that_one_or_nothing()
    {
        await Seed("T1", "backlog", "task");
        await Seed("T2", "backlog", "task");
        await using var server = await Start();

        (await Ok(server.CallAsync(ToolNames.ClaimNext, new() { ["item"] = "T2" }))).GetProperty("item").GetString().ShouldBe("T2");
        (await ErrorCode(server.CallAsync(ToolNames.ClaimNext, new() { ["item"] = "nope" }))).ShouldBe("no-ready-task");

        (await Stored("T1")).Fields.ShouldNotContainKey(LeaseFields.ClaimedBy);
    }

    [Fact]
    public async Task No_ready_task_writes_nothing()
    {
        await using var server = await Start();

        (await ErrorCode(server.CallAsync(ToolNames.ClaimNext))).ShouldBe("no-ready-task");

        Directory.Exists(Path.Combine(_dir, "items")).ShouldBeTrue(); // created empty by the store
        Directory.EnumerateFiles(Path.Combine(_dir, "items"), "*", SearchOption.AllDirectories).ShouldBeEmpty();
    }

    [Fact]
    public async Task Submit_moves_the_task_writes_its_sections_and_releases_the_lease()
    {
        await Seed("T1", "backlog", "task");
        await using var server = await Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext));

        var json = await Ok(server.CallAsync(ToolNames.Submit, new() { ["item"] = "T1", ["output"] = new Dictionary<string, object?> { ["notes"] = "Done it." } }));

        json.GetProperty("item").GetString().ShouldBe("T1");
        json.GetProperty("state").GetString().ShouldBe("done");
        json.GetProperty("dryRun").GetBoolean().ShouldBeFalse();
        json.GetProperty("steps").EnumerateArray().Select(s => (s.GetProperty("from").GetString(), s.GetProperty("to").GetString())).ShouldBe([("working", "done")]);
        var task = await Stored("T1");
        task.State.ShouldBe("done");
        task.Fields[LeaseFields.ClaimedBy].ShouldBeNull();
        task.Fields["notes"].ShouldBe("Done it.");
    }

    [Fact]
    public async Task Submit_files_the_children_it_names_and_lists_them_as_created()
    {
        await Seed("S", "open", "story");
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = "S",
            ["output"] = new Dictionary<string, object?>
            {
                ["items"] = new[] { new Dictionary<string, object?> { ["key"] = "a", ["title"] = "A", ["type"] = "task" } },
            },
        }));

        json.GetProperty("state").GetString().ShouldBe("planned");
        json.GetProperty("created").EnumerateArray().Select(c => c.GetString()).ShouldBe(["S.a"]);
        (await Stored("S.a")).State.ShouldBe("backlog");
    }

    [Fact]
    public async Task A_lone_move_is_the_trigger_and_several_must_be_named()
    {
        await Seed("T1", "backlog", "task");
        await Seed("T2", "backlog", "task");
        await Seed("S", "planned", "story");
        await using var server = await Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext, new() { ["item"] = "T1" }));
        var empty = new Dictionary<string, object?>();

        (await ErrorCode(server.CallAsync(ToolNames.Submit, new() { ["item"] = "S", ["output"] = empty }))).ShouldBe("ambiguous-transition");
        (await ErrorCode(server.CallAsync(ToolNames.Submit, new() { ["item"] = "T2", ["output"] = empty }))).ShouldBe("illegal-transition");
        (await Ok(server.CallAsync(ToolNames.Submit, new() { ["item"] = "S", ["trigger"] = "archive", ["output"] = empty }))).GetProperty("state").GetString().ShouldBe("archived");
        (await Ok(server.CallAsync(ToolNames.Submit, new() { ["item"] = "T1", ["output"] = new Dictionary<string, object?> { ["notes"] = "n" } }))).GetProperty("state").GetString().ShouldBe("done");
    }

    [Fact]
    public async Task Submit_and_dry_run_refuse_an_item_with_blocking_findings_and_write_nothing()
    {
        await Seed("W1", "weird", "task");
        await using var server = await Start();
        var before = await Stored("W1");
        var output = new Dictionary<string, object?> { ["notes"] = "n" };

        foreach (var dry in new[] { false, true })
        {
            var result = await server.CallAsync(ToolNames.Submit, new() { ["item"] = "W1", ["trigger"] = "complete", ["output"] = output, ["dryRun"] = dry });
            result.IsError.ShouldBe(true);
            TestServer.Json(result).GetProperty("violations").EnumerateArray().Select(v => v.GetProperty("code").GetString()).ShouldContain("undeclared-state");
        }

        Unchanged(await Stored("W1"), before);
    }

    [Fact]
    public async Task Dry_run_with_invalid_output_returns_violations_and_writes_nothing()
    {
        await Seed("T1", "backlog", "task");
        await using var server = await Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext));
        var claimed = await Stored("T1");

        var result = await server.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = "T1",
            ["output"] = new Dictionary<string, object?> { ["not-a-section"] = "x" },
            ["dryRun"] = true,
        });

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations").GetArrayLength().ShouldBeGreaterThan(0);
        Unchanged(await Stored("T1"), claimed);
    }

    [Fact]
    public async Task Dry_run_with_valid_output_lists_the_changes_and_writes_nothing()
    {
        await Seed("T1", "backlog", "task");
        await using var server = await Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext));
        var claimed = await Stored("T1");

        var json = await Ok(server.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = "T1",
            ["output"] = new Dictionary<string, object?> { ["notes"] = "n" },
            ["dryRun"] = true,
        }));

        json.GetProperty("dryRun").GetBoolean().ShouldBeTrue();
        json.GetProperty("state").GetString().ShouldBe("done");
        Unchanged(await Stored("T1"), claimed);
    }

    // The schema reports through the output-valid guard: a failing output is one schema-invalid, not one violation per problem.
    [Fact]
    public async Task A_schema_failure_is_one_schema_invalid_and_writes_nothing()
    {
        await Seed("T1", "backlog", "task");
        await using var server = await Start();
        await Ok(server.CallAsync(ToolNames.ClaimNext));
        var claimed = await Stored("T1");

        var result = await server.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = "T1",
            ["output"] = new Dictionary<string, object?> { ["notes"] = 1, ["bogus"] = 1 },
        });

        result.IsError.ShouldBe(true);
        TestServer.Json(result).GetProperty("violations").EnumerateArray().Select(v => v.GetProperty("code").GetString()).ShouldBe(["schema-invalid"]);
        Unchanged(await Stored("T1"), claimed);
    }

    // A side action files its children and leaves the item, its state and its lease alone.
    [Fact]
    public async Task Report_issue_files_a_flag_and_leaves_the_item_state()
    {
        await Seed("T1", "planned", "story");
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.Submit, new()
        {
            ["item"] = "T1",
            ["trigger"] = "report-issue",
            ["output"] = new Dictionary<string, object?>
            {
                ["items"] = new[] { new Dictionary<string, object?> { ["key"] = "gap", ["title"] = "Gap", ["type"] = "flag" } },
            },
        }));

        json.GetProperty("created").EnumerateArray().Select(c => c.GetString()).ShouldBe(["T1.gap"]);
        (await Stored("T1.gap")).State.ShouldBe("open");
        (await Stored("T1")).State.ShouldBe("planned");
    }

    [Fact]
    public async Task Output_that_is_not_an_object_is_refused()
    {
        await Seed("T1", "backlog", "task");
        await using var server = await Start();

        var result = await server.Client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = ToolNames.Submit,
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["item"] = JsonSerializer.SerializeToElement("T1"),
                    ["output"] = JsonSerializer.SerializeToElement("text"),
                    ["token"] = JsonSerializer.SerializeToElement(TestTokens.Mint("default", "dev", "dev-1")),
                },
            }, Ct);

        result.IsError.ShouldBe(true);
    }
}
