using System.Text.Json;
using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Security;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Mcp.Reading;
using ModelContextProtocol.Protocol;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// create_item and get_workflow(view=creates) through the MCP tools with the engine behind the seam: a `create:` in the workflow file, a FileStateStore.
public sealed class EngineCreateItemSeamTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-engine-create-item").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private const string Schema = """
        {"type":"object","required":["summary"],"properties":{"summary":{"type":"string","maxLength":20}},"additionalProperties":false}
        """;

    private const string Yaml = """
        roles: [dev, human]
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          summary: {type: string, contentMediaType: text/plain, title: Summary}

        types:
          story:
            root: {id-prefix: STORY-, id-width: 3}
            initial: open
            create:
              roles: dev
              output: {schema: story.json}
            states:
              open:
                actions:
                  close: {roles: dev, to: closed}
              closed: {}
          note:
            root: {id-prefix: NOTE-, id-width: 2}
            initial: open
            create:
              roles: human
              output: {schema: note.json}
            states:
              open: {}
        """;

    public EngineCreateItemSeamTests()
    {
        File.WriteAllText(Path.Combine(_dir, "story.json"), Schema);
        File.WriteAllText(Path.Combine(_dir, "note.json"), """{"type":"object","properties":{"title":{"type":"string"}},"additionalProperties":false}""");
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private Task<TestServer> Start(string role = "dev", string actor = "dev-1")
    {
        var config = new Dictionary<string, string?>
        {
            ["Workflows:default:Path"] = Path.Combine(_dir, "workflow.yaml"),
            ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
            ["CallLog:Enabled"] = "false",
        };
        return TestServer.StartAsync(role, actor, replace: s => _world.UseFor(s), config: config);
    }

    private static Dictionary<string, object?> Filing(object output, string name = "story") => new() { ["type"] = name, ["output"] = output };

    private static async Task<JsonElement> Ok(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldNotBe(true, TestServer.Json(result).ToString());
        return TestServer.Json(result);
    }

    private static async Task<JsonElement[]> Refused(Task<CallToolResult> call)
    {
        var result = await call;
        result.IsError.ShouldBe(true);
        return [.. TestServer.Json(result).GetProperty("violations").EnumerateArray()];
    }

    private async Task<IReadOnlyList<ItemSnapshot>> All() => await _store.Find(new ItemFilter(), Ct);

    [Fact]
    public async Task A_permitted_role_files_an_item_and_reads_it_back()
    {
        await using var server = await Start();

        var filed = await Ok(server.CallAsync(ToolNames.CreateItem, Filing(new { summary = "hello" })));

        filed.GetProperty("id").GetString().ShouldBe("STORY-001");
        filed.GetProperty("type").GetString().ShouldBe("story");
        filed.GetProperty("state").GetString().ShouldBe("open");
        var read = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "STORY-001" }));
        read.GetProperty("id").GetString().ShouldBe("STORY-001");
        var stored = (await _store.Get("STORY-001", Ct))!;
        stored.State.ShouldBe("open");
        stored.Fields[HierarchyFields.Type].ShouldBe("story");
        stored.Fields["summary"].ShouldBe("hello");
    }

    [Fact]
    public async Task An_unpermitted_role_is_refused_naming_the_role_and_nothing_is_written()
    {
        await using var server = await Start("human", "human-1");

        var violation = (await Refused(server.CallAsync(ToolNames.CreateItem, Filing(new { bogus = 1 })))).ShouldHaveSingleItem();

        violation.GetProperty("code").GetString().ShouldBe("role-denied");
        violation.GetProperty("message").GetString()!.ShouldNotContain("bogus");
        (await All()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Invalid_input_is_refused_and_nothing_is_written()
    {
        await using var server = await Start();

        var violations = await Refused(server.CallAsync(ToolNames.CreateItem, Filing(new { summary = new string('x', 40) })));

        violations.ShouldAllBe(v => v.GetProperty("code").GetString() != "internal-error");
        (await All()).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unknown_name_is_not_found_listing_only_names_the_role_may_use()
    {
        await using var server = await Start();

        var violation = (await Refused(server.CallAsync(ToolNames.CreateItem, Filing(new { summary = "x" }, "ghost")))).ShouldHaveSingleItem();

        violation.GetProperty("code").GetString().ShouldBe("not-found");
        var message = violation.GetProperty("message").GetString()!;
        message.ShouldContain("story");
        message.ShouldNotContain("note");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_blank_name_is_a_violation(string name)
    {
        await using var server = await Start();

        var violation = (await Refused(server.CallAsync(ToolNames.CreateItem, Filing(new { summary = "x" }, name)))).ShouldHaveSingleItem();

        violation.GetProperty("target").GetString().ShouldBe("name");
    }

    [Fact]
    public async Task Output_that_is_not_an_object_is_refused()
    {
        await using var server = await Start();

        var violation = (await Refused(server.CallAsync(ToolNames.CreateItem, Filing("text")))).ShouldHaveSingleItem();

        violation.GetProperty("code").GetString().ShouldBe("schema-invalid");
        (await All()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Ids_run_in_sequence_and_a_deleted_id_is_never_handed_out_again()
    {
        await using var server = await Start();

        (await Ok(server.CallAsync(ToolNames.CreateItem, Filing(new { summary = "a" })))).GetProperty("id").GetString().ShouldBe("STORY-001");
        (await Ok(server.CallAsync(ToolNames.CreateItem, Filing(new { summary = "b" })))).GetProperty("id").GetString().ShouldBe("STORY-002");
        var top = (await _store.Get("STORY-002", Ct))!;
        (await _store.Delete("STORY-002", top.Token, Ct)).IsOk.ShouldBeTrue();

        (await Ok(server.CallAsync(ToolNames.CreateItem, Filing(new { summary = "c" })))).GetProperty("id").GetString().ShouldBe("STORY-003");
    }

    [Fact]
    public async Task The_creates_view_offers_the_types_the_role_may_file_with_schema_and_binds()
    {
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["view"] = "creates" }));

        var offer = json.GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        offer.GetProperty("type").GetString().ShouldBe("story");
        offer.GetProperty("schema").GetProperty("required")[0].GetString().ShouldBe("summary");
        offer.GetProperty("binds").EnumerateArray().ShouldHaveSingleItem().GetProperty("part").GetString().ShouldBe("summary");
    }

    [Fact]
    public async Task A_role_sees_only_the_types_it_may_file()
    {
        await using var server = await Start("human", "human-1");

        var json = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["view"] = "creates" }));

        var offer = json.GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        offer.GetProperty("type").GetString().ShouldBe("note");
        offer.GetProperty("binds").EnumerateArray().ShouldHaveSingleItem().GetProperty("part").GetString().ShouldBe("title");
    }

    [Fact]
    public async Task A_role_with_no_create_for_the_type_is_refused()
    {
        await using var server = await Start("human", "human-1");

        (await server.CallAsync(ToolNames.CreateItem, Filing(new { summary = "x" }))).IsError.ShouldBe(true);
        (await All()).ShouldBeEmpty();
    }
}
