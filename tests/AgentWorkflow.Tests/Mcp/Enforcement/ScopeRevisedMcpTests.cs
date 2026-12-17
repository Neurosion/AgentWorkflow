using System.Text.Json;
using AgentWorkflow.Tests.Mcp.Reading;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// A task's scope replaced by `scope-revised` reaches the dev through the MCP tools: the claim's fileScope, check_file_scope
// and the submit's scope-offenders read the new list, and a revise under another actor's live lease keeps that lease.
public sealed class ScopeRevisedMcpTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-scope-mcp").FullName;

    private const string Yaml = """
        roles: [dev, architect, human, qa]
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          scope: {type: array, items: {type: string, pattern: "^(?![/\\\\]|[A-Za-z]:)(?!(.*[/\\\\])?\\.\\.([/\\\\]|$)).+$"}}
        types:
          task:
            file-scope: scope
            root: {id-prefix: T-, id-width: 3}
            initial: open
            shared:
              - in: non-terminal
                actions:
                  scope-revised: {roles: [architect, human], output: {schema: scope-revise.json}}
            states:
              open:
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                actions:
                  release: {roles: dev, to: open, if: {lease-claimed-by: true}, do: [lease-release]}
                  finish:
                    roles: dev
                    to: done
                    if: {lease-claimed-by: true}
                    output: {schema: finish.json}
                    before: [{command: scope-offenders, with: {paths: "$output.paths"}}]
                    do: [lease-release]
              done: {}
        """;

    private const string Schema = """
        {"type":"object","additionalProperties":false,"required":["scope"],"properties":{"scope":{"type":"array","minItems":1,"uniqueItems":true,"items":{"type":"string","pattern":"\\S"}}}}
        """;

    private const string FinishSchema = """
        {"type":"object","additionalProperties":false,"required":["paths"],"properties":{"paths":{"type":"array","items":{"type":"string","pattern":"\\S"}}}}
        """;

    private Dictionary<string, string?> Config()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        File.WriteAllText(Path.Combine(_dir, "scope-revise.json"), Schema);
        File.WriteAllText(Path.Combine(_dir, "finish.json"), FinishSchema);
        return TestServer.Config(Path.Combine(_dir, "workflow.yaml"));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    private static string Code(CallToolResult result) =>
        TestServer.Json(result).GetProperty("violations")[0].GetProperty("code").GetString()!;

    private static Dictionary<string, object?> Scope(params string[] paths) =>
        new() { ["item"] = "T-001", ["trigger"] = "scope-revised", ["output"] = new Dictionary<string, object?> { ["scope"] = paths } };

    private static Task SeedTask(TestServer server, string state = "open") =>
        server.SeedAsync("T-001", state, "task", fields: new Dictionary<string, object?> { ["title"] = "T", ["scope"] = new List<object?> { "src/old/**" } });

    [Fact]
    public async Task The_dev_claim_and_check_file_scope_use_the_revised_list_and_drop_the_old_one()
    {
        var config = Config();
        await using var architect = await TestServer.StartAsync("architect", "arch-1", config: config);
        await using var dev = await TestServer.StartAsync("dev", "dev-1", config: config);
        await SeedTask(architect);

        var revised = await architect.CallAsync("submit", Scope("src/new/**", "tests/new/**"));
        revised.IsError.ShouldNotBe(true, TestServer.Json(revised).ToString());

        var claim = await dev.CallAsync("claim_next", new() { ["item"] = "T-001" });
        claim.IsError.ShouldNotBe(true, TestServer.Json(claim).ToString());
        Strings(TestServer.Json(claim).GetProperty("fileScope")).ShouldBe(["src/new/**", "tests/new/**"]);

        var allowed = await dev.CallAsync("check_file_scope", new() { ["item"] = "T-001", ["path"] = "src/new/a.cs" });
        allowed.IsError.ShouldNotBe(true, TestServer.Json(allowed).ToString());
        var refused = await dev.CallAsync("check_file_scope", new() { ["item"] = "T-001", ["path"] = "src/old/a.cs" });
        refused.IsError.ShouldBe(true);
        Code(refused).ShouldBe("out-of-scope");
    }

    [Fact]
    public async Task A_revise_while_another_actor_holds_the_task_keeps_the_lease_and_the_dev_uses_the_new_list_without_a_re_claim()
    {
        var config = Config();
        await using var architect = await TestServer.StartAsync("architect", "arch-1", config: config);
        await using var dev = await TestServer.StartAsync("dev", "dev-1", config: config);
        await SeedTask(architect);
        (await dev.CallAsync("claim_next", new() { ["item"] = "T-001" })).IsError.ShouldNotBe(true);
        var before = TestServer.Json(await architect.CallAsync("get_item", new() { ["item"] = "T-001" })).GetProperty("lease");

        var revised = await architect.CallAsync("submit", Scope("src/old/**", "src/new/**"));

        revised.IsError.ShouldNotBe(true, TestServer.Json(revised).ToString());
        var after = TestServer.Json(await architect.CallAsync("get_item", new() { ["item"] = "T-001" })).GetProperty("lease");
        after.GetProperty("holder").GetString().ShouldBe(before.GetProperty("holder").GetString());
        after.GetProperty("expires").GetString().ShouldBe(before.GetProperty("expires").GetString());
        var allowed = await dev.CallAsync("check_file_scope", new() { ["item"] = "T-001", ["path"] = "src/new/a.cs" });
        allowed.IsError.ShouldNotBe(true, TestServer.Json(allowed).ToString());
        var inside = await dev.CallAsync("submit", Finish("src/new/a.cs"));
        inside.IsError.ShouldNotBe(true, TestServer.Json(inside).ToString());
    }

    [Fact]
    public async Task A_dev_cannot_revise_and_a_finished_task_has_no_revise()
    {
        var config = Config();
        await using var dev = await TestServer.StartAsync("dev", "dev-1", config: config);
        await using var human = await TestServer.StartAsync("human", "human-1", config: config);
        await SeedTask(dev);
        await dev.SeedAsync("T-002", "done", "task", fields: new Dictionary<string, object?> { ["title"] = "T", ["scope"] = new List<object?> { "src/old/**" } });

        var denied = await dev.CallAsync("submit", Scope("src/new/**"));
        denied.IsError.ShouldBe(true);
        Code(denied).ShouldBe("role-denied");

        var finished = Scope("src/new/**");
        finished["item"] = "T-002";
        var terminal = await human.CallAsync("submit", finished);
        terminal.IsError.ShouldBe(true);
        Code(terminal).ShouldBe("no-action");
    }

    private static Dictionary<string, object?> Finish(params string[] paths) =>
        new() { ["item"] = "T-001", ["trigger"] = "finish", ["output"] = new Dictionary<string, object?> { ["paths"] = paths } };

    [Fact]
    public async Task Submit_after_a_revise_accepts_a_newly_listed_path_and_refuses_one_outside_the_new_scope()
    {
        var config = Config();
        await using var architect = await TestServer.StartAsync("architect", "arch-1", config: config);
        await using var dev = await TestServer.StartAsync("dev", "dev-1", config: config);
        await SeedTask(architect);
        (await architect.CallAsync("submit", Scope("src/new/**"))).IsError.ShouldNotBe(true);
        (await dev.CallAsync("claim_next", new() { ["item"] = "T-001" })).IsError.ShouldNotBe(true);

        var outside = await dev.CallAsync("submit", Finish("src/new/a.cs", "src/old/a.cs"));

        outside.IsError.ShouldBe(true);
        Code(outside).ShouldBe("out-of-scope-files");
        var message = TestServer.Json(outside).GetProperty("violations")[0].GetProperty("message").GetString()!;
        message.ShouldContain("src/old/a.cs");
        message.ShouldNotContain("src/new/a.cs");

        var inside = await dev.CallAsync("submit", Finish("src/new/a.cs", "src/new/b/c.cs"));
        inside.IsError.ShouldNotBe(true, TestServer.Json(inside).ToString());
    }

    [Fact]
    public async Task After_a_release_a_second_revise_replaces_the_list_for_the_re_claim_check_file_scope_and_submit()
    {
        var config = Config();
        await using var architect = await TestServer.StartAsync("architect", "arch-1", config: config);
        await using var dev = await TestServer.StartAsync("dev", "dev-1", config: config);
        await SeedTask(architect);
        (await architect.CallAsync("submit", Scope("src/new/**"))).IsError.ShouldNotBe(true);
        (await dev.CallAsync("claim_next", new() { ["item"] = "T-001" })).IsError.ShouldNotBe(true);
        var released = await dev.CallAsync("submit", new() { ["item"] = "T-001", ["trigger"] = "release", ["output"] = new Dictionary<string, object?>() });
        released.IsError.ShouldNotBe(true, TestServer.Json(released).ToString());
        (await architect.CallAsync("submit", Scope("src/latest/**"))).IsError.ShouldNotBe(true);

        var claim = await dev.CallAsync("claim_next", new() { ["item"] = "T-001" });
        claim.IsError.ShouldNotBe(true, TestServer.Json(claim).ToString());
        Strings(TestServer.Json(claim).GetProperty("fileScope")).ShouldBe(["src/latest/**"]);
        (await dev.CallAsync("check_file_scope", new() { ["item"] = "T-001", ["path"] = "src/latest/a.cs" })).IsError.ShouldNotBe(true);
        var stale = await dev.CallAsync("check_file_scope", new() { ["item"] = "T-001", ["path"] = "src/new/a.cs" });
        stale.IsError.ShouldBe(true);
        Code(stale).ShouldBe("out-of-scope");
        var finish = await dev.CallAsync("submit", Finish("src/new/a.cs"));
        finish.IsError.ShouldBe(true);
        Code(finish).ShouldBe("out-of-scope-files");
    }
}
