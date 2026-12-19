using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The starter presets name `human` as their operator, so a newcomer reads the board with a human token on the operator connection.
public sealed class StarterPresetOperatorTests : IDisposable
{
    private const string Kanban = "kanban.workflow.yaml";
    private const string GettingStarted = "getting-started.workflow.yaml";

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-starter-operator").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly string[] BoardKeys = ["truncated", "scanned", "counts", "liveLeases", "transitions"];

    public static TheoryData<string, string> Operators => new() { { Kanban, "human" }, { GettingStarted, "human" } };

    public static TheoryData<string, string> NonOperators => new() { { Kanban, "agent" }, { GettingStarted, "dev" }, { GettingStarted, "reviewer" } };

    // The sample and its schemas laid out as a project folder: the schemas resolve next to the workflow file.
    private string Lay(string preset)
    {
        var schemas = Directory.CreateDirectory(Path.Combine(_dir, "schemas")).FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(SourceTree.Root, "samples", "schemas")))
            File.Copy(file, Path.Combine(schemas, Path.GetFileName(file)), overwrite: true);
        var path = Path.Combine(_dir, preset);
        File.Copy(Path.Combine(SourceTree.Root, "samples", preset), path, overwrite: true);
        return path;
    }

    // The role that creates and claims a card in the preset.
    private static string Worker(string preset) => preset == Kanban ? "agent" : "dev";

    private static Dictionary<string, object?> NewItem(string preset) => preset == Kanban
        ? new() { ["type"] = "card", ["output"] = new Dictionary<string, object?> { ["title"] = "Write the page" } }
        : new() { ["type"] = "task", ["output"] = new Dictionary<string, object?> { ["title"] = "Write the page", ["description"] = "Say hello." } };

    // One item created and claimed by the preset's working role on the agent connection; the config's store is shared with the operator one.
    private static async Task<string> StartOneItem(string preset, Dictionary<string, string?> config)
    {
        var agentConfig = new Dictionary<string, string?>(config);
        agentConfig.Remove("Server:Profile");
        await using var server = await TestServer.StartAsync(Worker(preset), "worker-1", config: agentConfig);
        var created = await server.CallAsync("create_item", NewItem(preset));
        created.IsError.ShouldNotBe(true, created.Content.ToString());
        var claimed = await server.CallAsync("claim_next");
        claimed.IsError.ShouldNotBe(true);
        return TestServer.Json(created).GetProperty("id").GetString()!;
    }

    private static Dictionary<string, string> Snapshot(Dictionary<string, string?> config) =>
        Directory.EnumerateFiles(config["Store:File:Root"]!, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(config["Store:File:Root"]!, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    private static string EnvFile(string dir, IDictionary<string, string?> config)
    {
        var path = Path.Combine(dir, "test.env");
        File.WriteAllLines(path, config.Where(c => c.Value is not null).Select(c => $"{c.Key.Replace(":", "__")}={c.Value}"));
        return path;
    }

    private static string Code(JsonElement body) => body.GetProperty("violations").EnumerateArray().Single().GetProperty("code").GetString()!;

    private static string Target(JsonElement body) => body.GetProperty("violations").EnumerateArray().Single().GetProperty("target").GetString()!;

    private static JsonObject TokenArgs(string role) => new() { ["token"] = TestTokens.Mint("default", role, role + "-1") };

    // TC1
    [Theory]
    [MemberData(nameof(Operators))]
    public async Task The_preset_operator_gets_the_board_over_the_operator_connection(string preset, string role)
    {
        var config = TestServer.OperatorConfig(Lay(preset));
        await StartOneItem(preset, config);
        await using var server = await TestServer.StartAsync(role, "operator-1", config: config);

        var first = await server.CallAsync("workflow_summary");
        var second = await server.CallAsync("workflow_summary");

        first.IsError.ShouldNotBe(true);
        var board = TestServer.Json(first);
        board.EnumerateObject().Select(p => p.Name).ShouldBe(BoardKeys, ignoreOrder: true);
        var states = board.GetProperty("counts").EnumerateArray().Single().GetProperty("states");
        states.EnumerateObject().Where(p => p.Value.GetInt32() > 0).Select(p => (p.Name, p.Value.GetInt32())).ShouldBe([(preset == Kanban ? "doing" : "in-progress", 1)]);
        board.GetProperty("liveLeases").GetRawText().ShouldContain("worker-1");
        var move = board.GetProperty("transitions").EnumerateArray().Single();
        (move.GetProperty("from").GetString(), move.GetProperty("to").GetString(), move.GetProperty("role").GetString())
            .ShouldBe(preset == Kanban ? ("todo", "doing", "agent") : ("open", "in-progress", "dev"));
        TestServer.Json(second).GetRawText().ShouldBe(board.GetRawText());
    }

    // TC2
    [Theory]
    [MemberData(nameof(Operators))]
    public async Task The_operator_connection_of_a_preset_offers_workflow_summary(string preset, string role)
    {
        await using var server = await TestServer.StartAsync(role, "operator-1", config: TestServer.OperatorConfig(Lay(preset)));

        (await server.ToolNamesAsync()).ShouldContain("workflow_summary");
    }

    // TC3
    [Theory]
    [MemberData(nameof(Operators))]
    public async Task The_preset_operator_gets_the_board_from_the_aw_summary_verb(string preset, string role)
    {
        var config = TestServer.OperatorConfig(Lay(preset));
        await StartOneItem(preset, config);
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(_dir, config)], TestContext.Current.CancellationToken);

        var reply = await runner.CallAsync("workflow_summary", TokenArgs(role), TestContext.Current.CancellationToken);

        reply.IsError.ShouldBeFalse(reply.Text);
        reply.Text.ShouldNotContain("role-denied");
        JsonDocument.Parse(reply.Text).RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(BoardKeys, ignoreOrder: true);
    }

    // TC4
    [Theory]
    [MemberData(nameof(NonOperators))]
    public async Task A_working_role_not_named_operator_is_role_denied_and_nothing_changes(string preset, string role)
    {
        var config = TestServer.OperatorConfig(Lay(preset));
        await StartOneItem(preset, config);
        var before = Snapshot(config);
        await using var server = await TestServer.StartAsync(role, role + "-1", config: config);

        var result = await server.CallAsync("workflow_summary");

        result.IsError.ShouldBe(true);
        var body = TestServer.Json(result);
        (Code(body), Target(body)).ShouldBe(("role-denied", "workflow_summary"));
        Snapshot(config).ShouldBe(before);
    }

    // TC5
    [Theory]
    [MemberData(nameof(NonOperators))]
    public async Task A_working_role_not_named_operator_is_role_denied_by_the_aw_summary_verb(string preset, string role)
    {
        var config = TestServer.OperatorConfig(Lay(preset));
        await StartOneItem(preset, config);
        var before = Snapshot(config);
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(_dir, config)], TestContext.Current.CancellationToken);

        var reply = await runner.CallAsync("workflow_summary", TokenArgs(role), TestContext.Current.CancellationToken);

        reply.IsError.ShouldBeTrue();
        var body = JsonDocument.Parse(reply.Text).RootElement;
        (Code(body), Target(body)).ShouldBe(("role-denied", "workflow_summary"));
        Snapshot(config).ShouldBe(before);
    }

    // TC6
    [Fact]
    public async Task Kanban_human_and_agent_still_take_finish_and_return_cards()
    {
        var config = TestServer.Config(Lay(Kanban));
        foreach (var role in new[] { "human", "agent" })
        {
            await using var server = await TestServer.StartAsync(role, role + "-1", config: config);
            var created = await server.CallAsync("create_item", NewItem(Kanban));
            created.IsError.ShouldNotBe(true);
            var id = TestServer.Json(created).GetProperty("id").GetString()!;

            var claimed = TestServer.Json(await server.CallAsync("claim_next", new() { ["item"] = id }));
            claimed.GetProperty("state").GetString().ShouldBe("doing");

            var returned = TestServer.Json(await server.CallAsync("submit", new() { ["item"] = id, ["output"] = new Dictionary<string, object?>(), ["trigger"] = "return" }));
            returned.GetProperty("state").GetString().ShouldBe("todo");

            (await server.CallAsync("claim_next", new() { ["item"] = id })).IsError.ShouldNotBe(true);
            var finished = TestServer.Json(await server.CallAsync("submit", new() { ["item"] = id, ["output"] = new Dictionary<string, object?>(), ["trigger"] = "finish" }));
            finished.GetProperty("state").GetString().ShouldBe("done");
        }
    }

    // TC7
    [Fact]
    public async Task Getting_started_human_takes_no_work_and_creates_nothing()
    {
        var config = TestServer.Config(Lay(GettingStarted));
        await using (var dev = await TestServer.StartAsync("dev", "dev-1", config: config))
            (await dev.CallAsync("create_item", NewItem(GettingStarted))).IsError.ShouldNotBe(true);
        var before = Snapshot(config);
        await using var human = await TestServer.StartAsync("human", "human-1", config: config);

        var claim = await human.CallAsync("claim_next");
        var create = await human.CallAsync("create_item", NewItem(GettingStarted));

        claim.IsError.ShouldBe(true);
        create.IsError.ShouldBe(true);
        (Code(TestServer.Json(claim)), Target(TestServer.Json(claim))).ShouldBe(("role-denied", "claim_next"));
        (Code(TestServer.Json(create)), Target(TestServer.Json(create))).ShouldBe(("role-denied", "create_item"));
        Snapshot(config).ShouldBe(before);
    }

    // TC8
    [Theory]
    [InlineData(GettingStarted, "human", true)]
    [InlineData(GettingStarted, "dev", false)]
    [InlineData(GettingStarted, "reviewer", false)]
    [InlineData(Kanban, "human", false)]
    [InlineData(Kanban, "agent", false)]
    public async Task Only_a_claim_free_role_reads_the_definition_by_default(string preset, string role, bool allowed)
    {
        await using var server = await TestServer.StartAsync(role, role + "-1", config: TestServer.Config(Lay(preset)));

        var result = await server.CallAsync("get_workflow", new() { ["view"] = "outline" });

        result.IsError.ShouldBe(!allowed);
        if (!allowed) Code(TestServer.Json(result)).ShouldBe("role-denied");
    }

    // TC16
    [Theory]
    [MemberData(nameof(Operators))]
    public async Task An_empty_board_is_served_not_refused(string preset, string role)
    {
        await using var server = await TestServer.StartAsync(role, "operator-1", config: TestServer.OperatorConfig(Lay(preset)));

        var result = await server.CallAsync("workflow_summary");

        result.IsError.ShouldNotBe(true);
        var board = TestServer.Json(result);
        board.GetRawText().ShouldBe(preset == Kanban
            ? """{"truncated":false,"scanned":0,"counts":[{"type":"card","states":{"todo":0,"doing":0,"done":0}}]}"""
            : """{"truncated":false,"scanned":0,"counts":[{"type":"task","states":{"open":0,"in-progress":0,"in-review":0,"done":0}}]}""");
    }

    // TC17
    [Theory]
    [InlineData("Human")]
    [InlineData("HUMAN")]
    [InlineData("owner")]
    public async Task A_role_name_that_is_not_exactly_the_operator_is_refused_at_session_start(string role)
    {
        await using var server = await TestServer.StartAsync(role, "operator-1", config: TestServer.OperatorConfig(Lay(Kanban)));

        var result = await server.CallAsync("workflow_summary");

        result.IsError.ShouldBe(true);
        var body = TestServer.Json(result);
        Code(body).ShouldBe("internal-error");
        body.GetProperty("violations")[0].GetProperty("message").GetString()!.ShouldContain($"Role '{role}' is not a session role of workflow 'default'");
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(SourceTree.Root, relative));

    private static IReadOnlyList<string> OperatorsOf(string preset)
    {
        var line = Read(Path.Combine("samples", preset)).Split('\n').Single(l => l.StartsWith("operators:", StringComparison.Ordinal));
        var list = line.Split('#')[0].Substring("operators:".Length).Trim().Trim('[', ']');
        return list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    public static TheoryData<string, string, string> BoardSteps => new()
    {
        { "README.md", Kanban, "human" },
        { "docs/getting-started.md", GettingStarted, "human" },
        { "docs/user-guide.md", Kanban, "human" },
    };

    // TC11
    [Theory]
    [MemberData(nameof(BoardSteps))]
    public void Every_documented_board_step_names_the_preset_operator(string doc, string preset, string role)
    {
        var text = Read(doc);

        text.ShouldContain("workflow_summary");
        text.ShouldContain($"`{role}`");
        text.ShouldMatch("(?i)operator (connection|profile)|workflow-operator");
        OperatorsOf(preset).ShouldContain(role);
    }

    // TC9
    [Theory]
    [InlineData("docs/user-guide.md")]
    [InlineData("docs/tool-reference.md")]
    public void The_operator_rule_is_stated_in_the_user_guide_and_tool_reference(string doc)
    {
        var text = Read(doc);

        text.ShouldContain("`operators:`");
        text.ShouldMatch("(?i)holds? no claim");
        text.ShouldContain("`kanban`");
        text.ShouldContain("getting-started");
        text.ShouldContain("`human`");
        text.ShouldMatch("(?s)`kanban`.{0,80}getting-started|getting-started.{0,80}`kanban`");
    }

    // TC10
    [Fact]
    public void The_user_guide_does_not_offer_human_as_a_no_claim_role_example()
    {
        Read("docs/user-guide.md").ShouldNotContain("(such as `human`)");
    }

    // TC12
    [Fact]
    public void The_getting_started_table_explains_human_and_the_operators_line()
    {
        var text = Read("docs/getting-started.md");

        text.ShouldContain("| `roles: [dev, reviewer, human]` |");
        text.ShouldContain("`human` takes no work");
        text.ShouldContain("| `operators: [human]` |");
        text.ShouldContain("so it may also call `get_workflow`");
    }

    // TC13
    [Fact]
    public void The_getting_started_board_step_mints_a_human_token_and_features_names_the_roles()
    {
        Read("docs/getting-started.md").ShouldContain("aw mint-token --env-file .agentworkflow/local.env --workflow default --role human --actor human-1");
        var row = Read("samples/features/FEATURES.md").Split('\n').Single(l => l.Contains("../getting-started.workflow.yaml"));
        row.ShouldContain("dev and reviewer work");
        row.ShouldContain("`human` reads the board");
    }
}
