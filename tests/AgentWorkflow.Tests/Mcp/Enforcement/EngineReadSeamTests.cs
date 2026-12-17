using System.Text.Json;
using AgentWorkflow.Mcp;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Security;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Mcp.Reading;
using ModelContextProtocol.Protocol;
using NSubstitute;
using Shouldly;
using AgentWorkflow.Application.Tools.Reading;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// get_item, get_context and query_work_items through the MCP tools with the engine behind the seam: a workflow file, a FileStateStore.
// Arguments, view shapes and error results are the tools' wire contract.
public sealed class EngineReadSeamTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset SentBackAt = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-engine-read").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private const string Yaml = """
        roles: [dev, qa]
        links:
          - {name: depends-on, inverse: required-by, sources: [task], targets: [task]}
        label: title
        parts:
          title: {type: string}
          tags: {type: array, items: {type: string}}
          estimate: {type: number}
          brief: {type: string, contentMediaType: text/plain, title: Brief}
          plan: {type: string, contentMediaType: text/plain, title: Plan}
          notes: {type: string, contentMediaType: text/plain, title: Notes}
          acceptance: {type: string, contentMediaType: text/plain, title: Acceptance}
          secret: {type: string, contentMediaType: text/plain, title: Secret}
          criteria:
            title: Acceptance Criteria
            type: array
            items:
              type: object
              additionalProperties: false
              required: [id, text]
              properties: {id: {type: string, pattern: "^AC[1-9][0-9]*$"}, text: {type: string, pattern: "\\S"}}
            aw-key: id
            aw-mint: {key: id, prefix: AC, shorthand: text}
            aw-edit: {replace: set, append: concat, patch: {upsert-by: id, existing: true}}

        types:
          story:
            initial: open
            states:
              open:
                actions:
                  archive: {roles: dev, to: archived}
              archived: {}
          task:
            initial: backlog
            states:
              backlog:
                context: {parent: acceptance, parts: [brief]}
                as:
                  qa: {context: {parts: [plan]}}
                actions:
                  claim: {roles: dev, to: working, lease: PT1H}
              working:
                context: {parts: [notes, brief, criteria]}
                actions:
                  finish: {roles: dev, to: done, if: {lease-claimed-by: true}, do: [lease-release]}
                  note: {roles: dev, side: true}
              done: {}
        """;

    public EngineReadSeamTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task Seed(string id, string state, string type, string? parent = null, params Dictionary<string, object?>[] extra)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        foreach (var more in extra)
            foreach (var (key, value) in more)
                fields[key] = value;
        (await _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct)).IsOk.ShouldBeTrue();
    }

    // Section parts by heading; each is stored under its part name (the heading, kebab-cased).
    private static Dictionary<string, object?> SectionsOf(params (string Heading, string Text)[] items) =>
        items.ToDictionary(i => i.Heading.ToLowerInvariant().Replace(' ', '-'), i => (object?)i.Text);

    private static List<object?> Criteria(params (string Id, string Text)[] entries) =>
        [.. entries.Select(e => (object?)new Dictionary<string, object?> { ["id"] = e.Id, ["text"] = e.Text })];

    private static string InAnHour => DateTimeOffset.UtcNow.AddHours(1).ToString("o");

    private Task<TestServer> Start(string actor = "dev-1", string role = "dev", int? max = null, bool operatorProfile = false, int? maxPartChars = null)
    {
        var config = new Dictionary<string, string?>
        {
            ["Workflows:default:Path"] = Path.Combine(_dir, "workflow.yaml"),
            ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
            ["CallLog:Enabled"] = "false",
        };
        if (max is { } m) config["Reporting:MaxItems"] = m.ToString();
        if (maxPartChars is { } chars) config["Views:MaxPartChars"] = chars.ToString();
        if (operatorProfile) config["Server:Profile"] = "operator";
        return TestServer.StartAsync(role, actor, replace: s => _world.UseFor(s), config: config);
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

    private static string[] Ids(JsonElement json) => [.. json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!)];

    private static Dictionary<string, string> Map(string key, string value) => new() { [key] = value };

    private async Task Seeded()
    {
        await Seed("S", "open", "story", null, new Dictionary<string, object?>
        {
            ["title"] = "A story",
            ["priority"] = 2L,
            ["tags"] = new List<object?> { "alpha", "beta" },
        });
        await Seed("T1", "backlog", "task", "S", SectionsOf(("Brief", "Build the thing"), ("Plan", "Step one")), new Dictionary<string, object?>
        {
            ["title"] = "First task",
            ["priority"] = 1L,
            ["estimate"] = 5L,
            [Relations.Key] = Relations.Encode(new Relations(new Dictionary<string, IReadOnlyList<string>> { ["depends-on"] = ["T2"] })),
        });
        await Seed("T2", "working", "task", "S", SectionsOf(("Notes", "n1")), new Dictionary<string, object?>
        {
            ["title"] = "Second task",
            [LeaseFields.ClaimedBy] = "dev-1",
            [LeaseFields.Expires] = InAnHour,
        });
        await Seed("T3", "done", "task", "S", new Dictionary<string, object?> { ["title"] = "Third task" });
        await Seed("T4", "backlog", "task", "S", new Dictionary<string, object?>
        {
            ["title"] = "Held elsewhere",
            [LeaseFields.ClaimedBy] = "other",
            [LeaseFields.Expires] = InAnHour,
        });
        await Seed("P", "open", "story", null, SectionsOf(("Acceptance", "Must ship"), ("Secret", "hidden")));
        await Seed("C1", "backlog", "task", "P", new Dictionary<string, object?> { ["title"] = "Child of P" });
    }

    [Fact]
    public async Task Get_item_reads_fields_facets_moves_relations_and_children()
    {
        await Seeded();
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetItem, Include("T1", "parts", "parent", "stageRole", "priority", "role", "claimBlockers", "moves", "relations")));

        json.GetProperty("id").GetString().ShouldBe("T1");
        json.GetProperty("type").GetString().ShouldBe("task");
        json.GetProperty("label").GetString().ShouldBe("First task");
        json.GetProperty("parts").GetProperty("estimate").GetInt32().ShouldBe(5);
        json.GetProperty("parts").TryGetProperty("brief", out _).ShouldBeFalse();
        json.GetProperty("state").GetString().ShouldBe("backlog");
        json.GetProperty("parent").GetString().ShouldBe("S");
        json.GetProperty("stageRole").GetString().ShouldBe("dev");
        json.GetProperty("priority").GetInt32().ShouldBe(1);
        json.GetProperty("role").GetString().ShouldBe("dev");
        json.TryGetProperty("claimBlockers", out _).ShouldBeFalse();
        var claim = json.GetProperty("moves").EnumerateArray().Single();
        claim.GetProperty("trigger").GetString().ShouldBe("claim");
        claim.GetProperty("to").GetString().ShouldBe("working");
        claim.GetProperty("permitted").GetBoolean().ShouldBeTrue();
        json.GetProperty("relations").EnumerateArray().Select(r => (r.GetProperty("kind").GetString(), r.GetProperty("target").GetString()))
            .ShouldBe([("depends-on", "T2")]);
    }

    private async Task<JsonElement> GetWithTitle(string title, int? maxPartChars)
    {
        await Seeded();
        await Seed("L1", "backlog", "task", "S", new Dictionary<string, object?> { ["title"] = title });
        await using var server = await Start(maxPartChars: maxPartChars);
        return (await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "L1" }))).Clone();
    }

    [Fact]
    public async Task Get_item_cuts_a_part_past_the_limit_and_names_its_full_length()
    {
        var json = await GetWithTitle("0123456789ABCDE", maxPartChars: 10);

        json.GetProperty("parts").GetProperty("title").GetString().ShouldBe("0123456789");
        json.GetProperty("truncatedParts").GetProperty("title").GetInt32().ShouldBe(15);
    }

    [Fact]
    public async Task Get_item_cuts_at_200_characters_when_no_limit_is_set()
    {
        var json = await GetWithTitle(new string('x', 250), maxPartChars: null);

        json.GetProperty("parts").GetProperty("title").GetString()!.Length.ShouldBe(200);
        json.GetProperty("truncatedParts").GetProperty("title").GetInt32().ShouldBe(250);
    }

    [Fact]
    public async Task Get_item_leaves_a_part_at_the_limit_uncut()
    {
        var json = await GetWithTitle("0123456789", maxPartChars: 10);

        json.GetProperty("parts").GetProperty("title").GetString().ShouldBe("0123456789");
        json.TryGetProperty("truncatedParts", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Get_item_leaves_non_string_parts_and_the_label_whole()
    {
        await Seeded();
        await using var server = await Start(maxPartChars: 1);

        var json = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "T1" }));

        json.GetProperty("parts").GetProperty("estimate").GetInt32().ShouldBe(5);
        json.GetProperty("label").GetString().ShouldBe("First task");
        json.GetProperty("truncatedParts").GetProperty("title").GetInt32().ShouldBe(10);
    }

    [Fact]
    public async Task Get_item_shows_the_inverse_of_a_stored_relation_to_its_target()
    {
        await Seeded();
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetItem, Include("T2", "relations", "lease")));

        json.GetProperty("relations").EnumerateArray().Select(r => (r.GetProperty("kind").GetString(), r.GetProperty("target").GetString()))
            .ShouldBe([("required-by", "T1")]);
        json.GetProperty("lease").GetProperty("holder").GetString().ShouldBe("dev-1");
        json.GetProperty("lease").GetProperty("live").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Get_item_marks_a_side_action_and_names_where_a_move_lands()
    {
        await Seeded();
        await using var server = await Start();

        var moves = (await Ok(server.CallAsync(ToolNames.GetItem, Include("T2", "moves")))).GetProperty("moves").EnumerateArray().ToList();

        moves.Single(m => m.GetProperty("trigger").GetString() == "finish").GetProperty("to").GetString().ShouldBe("done");
        var note = moves.Single(m => m.GetProperty("trigger").GetString() == "note");
        note.GetProperty("side").GetBoolean().ShouldBeTrue();
        note.TryGetProperty("to", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Get_item_lists_a_blocked_move_as_not_permitted_with_its_blockers()
    {
        await Seeded();
        await using var server = await Start(actor: "dev-2");

        var moves = (await Ok(server.CallAsync(ToolNames.GetItem, Include("T2", "moves")))).GetProperty("moves").EnumerateArray().ToList();

        var finish = moves.Single(m => m.GetProperty("trigger").GetString() == "finish");
        finish.GetProperty("permitted").GetBoolean().ShouldBeFalse();
        finish.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("code").GetString()).ShouldBe(["lease-not-held"]);
        moves.Single(m => m.GetProperty("trigger").GetString() == "note").GetProperty("permitted").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Get_item_reports_blocking_findings_which_stop_every_move_and_warnings_which_do_not()
    {
        await Seeded();
        await Seed("X1", "backlog", "task", "ghost");
        await Seed("X2", "working", "task", "S", new Dictionary<string, object?> { [LeaseFields.Assignee] = "nobody", [LeaseFields.ClaimedBy] = "dev-9" });
        await using var server = await Start();

        var orphan = await Ok(server.CallAsync(ToolNames.GetItem, Include("X1", "reconcile", "moves")));
        var warned = await Ok(server.CallAsync(ToolNames.GetItem, Include("X2", "reconcile")));
        var clean = await Ok(server.CallAsync(ToolNames.GetItem, Include("T1", "reconcile")));

        orphan.GetProperty("reconcile").GetProperty("blocking").EnumerateArray().Select(b => b.GetProperty("code").GetString()).ShouldBe(["illegal-child"]);
        orphan.GetProperty("moves").EnumerateArray().ShouldAllBe(m => !m.GetProperty("permitted").GetBoolean());
        warned.GetProperty("reconcile").TryGetProperty("blocking", out _).ShouldBeFalse();
        warned.GetProperty("reconcile").GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString())
            .Order().ShouldBe(["malformed-lease", "unknown-assignee", "untracked-history"]);
        clean.TryGetProperty("reconcile", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Reconcile_flags_an_undeclared_state_a_broken_history_and_a_looping_parent()
    {
        await Seeded();
        await Seed("U1", "weird", "task", "S");
        await Seed("H1", "done", "task", "S", new Dictionary<string, object?>
        {
            [TransitionLog.Key] = TransitionLog.Encode(new TransitionLog([
                new LogEntry("task:backlog/claim", "backlog", "working", "dev", 1, true, "dev-1", ""),
                new LogEntry("task:working/finish", "backlog", "done", "dev", 2, true, "dev-1", ""),
            ])),
        });
        await Seed("L1", "backlog", "task", "L2");
        await Seed("L2", "backlog", "task", "L1");
        await using var server = await Start();

        async Task<string[]> Blocking(string id) =>
            [.. (await Ok(server.CallAsync(ToolNames.GetItem, Include(id, "reconcile")))).GetProperty("reconcile").GetProperty("blocking")
                .EnumerateArray().Select(b => b.GetProperty("code").GetString()!)];

        (await Blocking("U1")).ShouldBe(["undeclared-state"]);
        (await Blocking("H1")).ShouldBe(["unreachable-state"]);
        (await Blocking("L1")).ShouldBe(["hierarchy-cycle"]);
    }

    [Fact]
    public async Task Get_item_counts_finished_children_unless_asked_to_list_them()
    {
        await Seeded();
        await using var server = await Start();

        var counted = await Ok(server.CallAsync(ToolNames.GetItem, Include("S", "children", "parts", "claimBlockers")));
        var listedArgs = Include("S", "children");
        listedArgs["includeTerminal"] = true;
        var listed = await Ok(server.CallAsync(ToolNames.GetItem, listedArgs));

        counted.GetProperty("children").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ShouldBe(["T1", "T2", "T4"]);
        counted.GetProperty("finishedChildren").EnumerateArray().Select(c => (c.GetProperty("state").GetString(), c.GetProperty("count").GetInt32()))
            .ShouldBe([("done", 1)]);
        listed.GetProperty("children").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ShouldBe(["T1", "T2", "T3", "T4"]);
        listed.TryGetProperty("finishedChildren", out _).ShouldBeFalse();
        counted.GetProperty("parts").GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ShouldBe(["alpha", "beta"]);
        counted.TryGetProperty("claimBlockers", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Get_item_names_what_stops_a_claim_held_by_someone_else()
    {
        await Seeded();
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetItem, Include("T4", "claimBlockers")));

        json.GetProperty("claimBlockers").GetArrayLength().ShouldBe(1);
        json.GetProperty("claimBlockers")[0].GetProperty("code").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Get_item_history_follows_the_log_and_the_window()
    {
        await Seeded();
        await using var server = await Start();
        (await Ok(server.CallAsync(ToolNames.ClaimNext, new() { ["item"] = "T1" }))).GetProperty("state").GetString().ShouldBe("working");

        var all = await Ok(server.CallAsync(ToolNames.GetItem, Include("T1", "history")));
        var noneArgs = Include("T1", "history");
        noneArgs["to"] = "2000-01-01T00:00:00Z";
        var none = await Ok(server.CallAsync(ToolNames.GetItem, noneArgs));

        var entry = all.GetProperty("history").EnumerateArray().Single();
        (entry.GetProperty("from").GetString(), entry.GetProperty("to").GetString(), entry.GetProperty("role").GetString()).ShouldBe(("backlog", "working", "dev"));
        entry.GetProperty("actor").GetString().ShouldBe("dev-1");
        none.TryGetProperty("history", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task Get_item_refuses_an_unknown_item_and_a_backwards_window()
    {
        await Seeded();
        await using var server = await Start();

        (await ErrorCode(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "NOPE-1" }))).ShouldBe("not-found");
        (await ErrorCode(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "T1", ["from"] = "2026-02-01T00:00:00Z", ["to"] = "2026-01-01T00:00:00Z" })))
            .ShouldBe("rejected");
    }

    private static Dictionary<string, object?> Include(string item, params string[] parts) => new() { ["item"] = item, ["include"] = parts };

    private static HashSet<string> Keys(JsonElement json) => [.. json.EnumerateObject().Select(p => p.Name)];

    // TC19
    [Fact]
    public async Task TC19_a_default_get_item_reply_carries_identity_and_the_default_parts_only()
    {
        await Seeded();
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetItem, new() { ["item"] = "T1" }));

        var keys = Keys(json);
        keys.IsSupersetOf(["id", "type", "label", "state", "parts"]).ShouldBeTrue(string.Join(", ", keys));
        keys.IsSubsetOf(["id", "type", "label", "state", "parts", "truncatedParts", "parent", "stageRole", "lease", "assignee", "priority"]).ShouldBeTrue(string.Join(", ", keys));
        json.GetProperty("parts").EnumerateObject().Select(p => p.Name).Order().ShouldBe(["estimate", "title"]);
        json.GetProperty("parts").GetProperty("title").GetString().ShouldBe("First task");
    }

    // TC20
    [Fact]
    public async Task TC20_get_item_with_moves_only_sends_identity_and_moves()
    {
        await Seeded();
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetItem, Include("T1", "moves")));

        Keys(json).ShouldBe(["id", "type", "label", "state", "moves"], ignoreOrder: true);
        json.GetProperty("moves").EnumerateArray().Select(m => m.GetProperty("trigger").GetString()).ShouldBe(["claim"]);
    }

    // TC21
    [Fact]
    public async Task TC21_get_item_with_children_and_relations_sends_exactly_those_parts()
    {
        await Seeded();
        await Seed("T1a", "backlog", "task", "T1", new Dictionary<string, object?> { ["title"] = "Child of T1" });
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetItem, Include("T1", "children", "relations")));

        Keys(json).ShouldBe(["id", "type", "label", "state", "children", "relations"], ignoreOrder: true);
        json.GetProperty("children").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ShouldBe(["T1a"]);
        json.GetProperty("relations").EnumerateArray().Select(r => (r.GetProperty("kind").GetString(), r.GetProperty("target").GetString()))
            .ShouldBe([("depends-on", "T2")]);
    }

    // TC22
    [Fact]
    public async Task TC22_get_item_refuses_an_unknown_part_before_reading_the_item()
    {
        var getItem = Substitute.For<IGetItemFlow>();
        var tools = new ReadTools(getItem, Substitute.For<IQueryFlow>(), Substitute.For<IGetContextFlow>());

        var reply = await tools.GetItemAsync("T1", include: ["bogus"], ct: Ct);

        reply.IsError.ShouldBeTrue();
        using var doc = JsonDocument.Parse(reply.Text);
        var violation = doc.RootElement.GetProperty("violations").EnumerateArray().ShouldHaveSingleItem();
        violation.GetProperty("code").GetString().ShouldBe("invalid-argument");
        violation.GetProperty("target").GetString().ShouldBe("include");
        violation.GetProperty("message").GetString().ShouldBe(
            "Unknown reply part 'bogus' for get_item; valid: parts, parent, stageRole, lease, assignee, priority, role, moves, reconcile, claimBlockers, derived, relations, children, history");
        getItem.ReceivedCalls().ShouldBeEmpty();
    }

    // TC23
    [Fact]
    public async Task TC23_get_item_filters_still_apply_to_selected_children_and_history()
    {
        await Seeded();
        await Seed("T1d", "done", "task", "T1", new Dictionary<string, object?> { ["title"] = "Finished child" });
        await using var server = await Start();
        (await Ok(server.CallAsync(ToolNames.ClaimNext, new() { ["item"] = "T1" }))).GetProperty("state").GetString().ShouldBe("working");

        var inWindow = Include("T1", "children", "history");
        inWindow["includeTerminal"] = true;
        inWindow["from"] = "2000-01-01T00:00:00Z";
        var outOfWindow = Include("T1", "children", "history");
        outOfWindow["to"] = "2000-01-01T00:00:00Z";
        var listed = await Ok(server.CallAsync(ToolNames.GetItem, inWindow));
        var counted = await Ok(server.CallAsync(ToolNames.GetItem, outOfWindow));
        var identity = await Ok(server.CallAsync(ToolNames.GetItem, Include("T1")));

        listed.GetProperty("children").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ShouldBe(["T1d"]);
        listed.GetProperty("history").EnumerateArray().Select(h => (h.GetProperty("from").GetString(), h.GetProperty("to").GetString()))
            .ShouldBe([("backlog", "working")]);
        counted.TryGetProperty("children", out _).ShouldBeFalse();
        counted.GetProperty("finishedChildren").EnumerateArray().Select(c => (c.GetProperty("state").GetString(), c.GetProperty("count").GetInt32()))
            .ShouldBe([("done", 1)]);
        counted.TryGetProperty("history", out _).ShouldBeFalse();
        Keys(identity).ShouldBe(["id", "type", "label", "state"], ignoreOrder: true);
    }

    [Fact]
    public async Task Get_context_returns_the_stage_projection_in_order_and_the_parent_index()
    {
        await Seeded();
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "C1", ["stage"] = "backlog" }));
        var own = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "T2", ["stage"] = "working" }));

        json.TryGetProperty("parts", out _).ShouldBeFalse();
        json.GetProperty("parent").GetProperty("id").GetString().ShouldBe("P");
        json.GetProperty("parent").GetProperty("index").EnumerateArray().Select(e => (e.GetProperty("name").GetString(), e.GetProperty("chars").GetInt32()))
            .ShouldBe([("acceptance", "Must ship".Length)]);
        own.GetProperty("parts").EnumerateObject().Select(p => p.Name).ShouldBe(["notes"]);
    }

    [Fact]
    public async Task Get_context_renders_the_criteria_entry_as_AC_lines()
    {
        await Seed("T9", "working", "task", null, SectionsOf(("Notes", "n")), new() { ["criteria"] = Criteria(("AC1", "first"), ("AC2", "second")) });
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "T9", ["stage"] = "working" }));

        json.GetProperty("parts").EnumerateObject().Select(p => p.Name).ShouldBe(["notes", "criteria"]);
        json.GetProperty("parts").GetProperty("criteria").GetString().ShouldBe("AC1: first\nAC2: second");
    }

    // US-180: the context claim_next embeds is the get_context answer for the stage the claim landed in, criteria included.
    [Fact]
    public async Task Claim_next_context_equals_get_context_for_the_stage_criteria_included()
    {
        await Seed("S", "open", "story", null, new Dictionary<string, object?> { ["title"] = "A story" });
        await Seed("T8", "backlog", "task", "S", SectionsOf(("Brief", "Build it"), ("Notes", "n")), new()
        {
            ["title"] = "Claimable",
            ["criteria"] = Criteria(("AC1", "first"), ("AC2", "second")),
        });
        await using var server = await Start();

        var claimed = await Ok(server.CallAsync(ToolNames.ClaimNext, new() { ["item"] = "T8" }));
        var stage = claimed.GetProperty("state").GetString();
        var asked = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "T8", ["stage"] = stage }));

        claimed.GetProperty("context").GetProperty("parts").GetProperty("criteria").GetString().ShouldBe("AC1: first\nAC2: second");
        claimed.GetProperty("context").GetRawText().ShouldBe(asked.GetRawText());
    }

    [Fact]
    public async Task Get_context_lists_only_parts_the_stage_declares_and_the_item_has()
    {
        await Seeded();
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "T1", ["stage"] = "backlog" }));

        json.GetProperty("parts").EnumerateObject().Select(p => p.Name).ShouldBe(["brief"]);
        json.GetProperty("parts").GetProperty("brief").GetString().ShouldBe("Build the thing");
    }

    [Fact]
    public async Task Get_context_applies_the_callers_role_override()
    {
        await Seeded();
        await using var server = await Start("qa-1", "qa");

        var json = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "T1", ["stage"] = "backlog" }));

        json.GetProperty("parts").EnumerateObject().Select(p => p.Name).ShouldBe(["plan"]);
    }

    [Fact]
    public async Task Get_context_fetches_one_declared_parent_part_and_nothing_else()
    {
        await Seeded();
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "C1", ["stage"] = "backlog", ["part"] = "acceptance", ["parent"] = true }));

        json.GetProperty("part").GetProperty("text").GetString().ShouldBe("Must ship");
        (await ErrorCode(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "C1", ["stage"] = "backlog", ["part"] = "secret", ["parent"] = true })))
            .ShouldBe("part-not-readable");
        (await ErrorCode(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "C1", ["stage"] = "backlog", ["part"] = "acceptance" })))
            .ShouldBe("part-not-readable");
    }

    [Fact]
    public async Task Get_context_refuses_an_unknown_stage_and_an_unknown_item()
    {
        await Seeded();
        await using var server = await Start();

        (await ErrorCode(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "T1", ["stage"] = "nowhere" }))).ShouldBe("not-found");
        (await ErrorCode(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "NOPE-1", ["stage"] = "backlog" }))).ShouldBe("not-found");
    }

    [Fact]
    public async Task Get_context_accepts_only_the_states_a_claim_starts_at_or_lands_in()
    {
        await Seeded();
        await using var server = await Start();

        (await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "T2", ["stage"] = "backlog" }))).GetProperty("stage").GetString().ShouldBe("backlog");
        (await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "T2", ["stage"] = "working" }))).GetProperty("stage").GetString().ShouldBe("working");
        (await ErrorCode(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "T2", ["stage"] = "done" }))).ShouldBe("rejected");
        (await ErrorCode(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "S", ["stage"] = "open" }))).ShouldBe("rejected");
    }

    [Fact]
    public async Task Get_context_carries_unresolved_feedback_and_the_last_review()
    {
        await Seed("R1", "backlog", "task", null, new Dictionary<string, object?>
        {
            [Activities.Key] = Activities.Encode(new Activities([
                new ActivityRecord("review-pass", "findings", "fix it", "qa-1", SentBackAt, SentBackAt.AddHours(1), null, [new ActivityFinding("A", "first")]),
                new ActivityRecord("review-pass", "findings", "again", "qa-1", SentBackAt.AddDays(1), null, null, [new ActivityFinding("B", "second")]),
            ])),
        });
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.GetContext, new() { ["item"] = "R1", ["stage"] = "backlog" }));

        var feedback = json.GetProperty("feedback").EnumerateArray().Single();
        feedback.GetProperty("note").GetString().ShouldBe("again");
        feedback.GetProperty("by").GetString().ShouldBe("qa-1");
        feedback.GetProperty("findings")[0].GetProperty("title").GetString().ShouldBe("B");
        json.GetProperty("lastReview").GetProperty("note").GetString().ShouldBe("again");
    }

    [Fact]
    public async Task Query_lists_every_item_of_a_declared_type_with_no_predicate()
    {
        await Seeded();
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.QueryWorkItems));

        Ids(json).ShouldBe(["C1", "P", "S", "T1", "T2", "T3", "T4"]);
        json.GetProperty("truncated").GetBoolean().ShouldBeFalse();
        var first = json.GetProperty("items")[0];
        (first.GetProperty("type").GetString(), first.GetProperty("label").GetString(), first.GetProperty("state").GetString(), first.GetProperty("parent").GetString())
            .ShouldBe(("task", "Child of P", "backlog", "P"));
    }

    [Fact]
    public async Task Query_matches_fields_parts_relations_and_text()
    {
        await Seeded();
        await using var server = await Start();

        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = new Dictionary<string, string> { ["type"] = "task", ["status"] = "backlog", ["parent"] = "S" } })))
            .ShouldBe(["T1", "T4"]);
        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = Map("owner", "dev-1") }))).ShouldBe(["T2"]);
        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["parts"] = Map("estimate", "5") }))).ShouldBe(["T1"]);
        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = Map("priority", "1") }))).ShouldBe(["T1"]);
        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["parts"] = Map("tags", "alpha") }))).ShouldBe(["S"]);
        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["relations"] = Map("depends-on", "T2") }))).ShouldBe(["T1"]);
        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["match"] = Map("brief", "^Build") }))).ShouldBe(["T1"]);
        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["parts"] = Map("title", "A story") }))).ShouldBe(["S"]);
    }

    [Fact]
    public async Task Query_refuses_an_undeclared_field_or_part_and_a_bad_pattern()
    {
        await Seeded();
        await using var server = await Start();

        (await ErrorCode(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = Map("colour", "red") }))).ShouldBe("not-supported");
        (await ErrorCode(server.CallAsync(ToolNames.QueryWorkItems, new() { ["match"] = Map("brief", "(?<=a)b") }))).ShouldBe("rejected");
        (await ErrorCode(server.CallAsync(ToolNames.QueryWorkItems, new() { ["parts"] = Map("colour", "red") }))).ShouldBe("not-supported");
        (await ErrorCode(server.CallAsync(ToolNames.QueryWorkItems, new() { ["match"] = Map("colour", "x") }))).ShouldBe("rejected");
    }

    [Fact]
    public async Task Query_groups_by_state_and_validates_the_grouping()
    {
        await Seeded();
        await using var server = await Start();

        var byState = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["fields"] = Map("type", "task"), ["groupBy"] = "state" }));

        byState.GetProperty("counts").EnumerateArray().Select(c => (c.GetProperty("key").GetString(), c.GetProperty("count").GetInt32()))
            .ShouldBe([("backlog", 3), ("done", 1), ("working", 1)]);
        (await ErrorCode(server.CallAsync(ToolNames.QueryWorkItems, new() { ["groupBy"] = "colour" }))).ShouldBe("rejected");
        (await ErrorCode(server.CallAsync(ToolNames.QueryWorkItems, new() { ["groupBy"] = "stage" }))).ShouldBe("rejected");
        (await ErrorCode(server.CallAsync(ToolNames.QueryWorkItems, new() { ["from"] = "2026-01-01T00:00:00Z" }))).ShouldBe("rejected");
    }

    [Fact]
    public async Task Query_caps_the_answer_and_says_truncated()
    {
        await Seeded();
        await using var server = await Start(max: 3);

        var json = await Ok(server.CallAsync(ToolNames.QueryWorkItems));

        Ids(json).ShouldBe(["C1", "P", "S"]);
        json.GetProperty("truncated").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Query_ready_lists_what_a_claim_would_take_in_claim_order_a_child_follows_its_unranked_parent_and_leased_items_are_skipped()
    {
        await Seeded();
        await Seed("T5", "backlog", "task", "S", new Dictionary<string, object?> { ["title"] = "Urgent", ["priority"] = 0L });
        await using var server = await Start();

        var json = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["ready"] = true }));

        Ids(json).ShouldBe(["T1", "T5", "C1"]);
        json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("held").GetBoolean()).ShouldBe([false, false, false]);
        (await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["ready"] = true, ["fields"] = Map("parent", "P") }))).GetProperty("items").GetArrayLength().ShouldBe(1);
        await Ok(server.CallAsync(ToolNames.ClaimNext, new() { ["item"] = "T5" }));
        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["ready"] = true }))).ShouldBe(["T1", "C1"]);
    }

    [Fact]
    public async Task Query_ready_for_a_role_with_no_claim_route_lists_nothing()
    {
        await Seeded();
        await using var server = await Start("qa-1", "qa");

        Ids(await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["ready"] = true }))).ShouldBe([]);
    }

    [Fact]
    public async Task Query_sent_back_breaks_count_ties_by_priority_then_age_then_id()
    {
        await Seed("A", "backlog", "task", null, Back(1), new Dictionary<string, object?> { [SystemParts.CreatedAt] = 300L });
        await Seed("B", "backlog", "task", null, Back(1), new Dictionary<string, object?> { [SystemParts.CreatedAt] = 100L });
        await Seed("C", "backlog", "task", null, Back(2), new Dictionary<string, object?> { [SystemParts.CreatedAt] = 900L });
        await Seed("D", "backlog", "task", null, Back(1), new Dictionary<string, object?> { [HierarchyFields.Priority] = 1L, [SystemParts.CreatedAt] = 800L });
        await using var server = await Start();

        var rows = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["sentBack"] = true }));

        Ids(rows).ShouldBe(["C", "D", "B", "A"]);
    }

    [Fact]
    public async Task Query_sent_back_counts_findings_in_the_window_most_first_and_groups_by_stage()
    {
        await Seed("R1", "backlog", "task", null, Back(1));
        await Seed("R2", "backlog", "task", null, Back(2));
        await Seed("R3", "backlog", "task");
        await using var server = await Start();

        var rows = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["sentBack"] = true }));
        var late = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["sentBack"] = true, ["from"] = "2026-03-02T00:00:00Z" }));
        var stages = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["sentBack"] = true, ["groupBy"] = "stage" }));

        rows.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("id").GetString(), i.GetProperty("sendBacks").GetInt32())).ShouldBe([("R2", 2), ("R1", 1)]);
        late.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("id").GetString(), i.GetProperty("sendBacks").GetInt32())).ShouldBe([("R2", 1)]);
        stages.GetProperty("counts").EnumerateArray().Select(c => (c.GetProperty("type").GetString(), c.GetProperty("key").GetString(), c.GetProperty("count").GetInt32()))
            .ShouldBe([("task", "working", 3)]);
    }

    // ---- reports ----

    [Fact]
    public async Task Workflow_summary_counts_declared_states_with_zeros_splits_leases_and_lists_transitions()
    {
        await Seeded();
        await Seed("T5", "working", "task", "S", new Dictionary<string, object?>
        {
            [LeaseFields.ClaimedBy] = "dev-3",
            [LeaseFields.Expires] = DateTimeOffset.UtcNow.AddHours(-1).ToString("o"),
        });
        await using var dev = await Start();
        (await Ok(dev.CallAsync(ToolNames.ClaimNext, new() { ["item"] = "T1" }))).GetProperty("item").GetString().ShouldBe("T1");
        await using var server = await Start(role: "qa", actor: "qa-1", operatorProfile: true);

        var json = await Ok(server.CallAsync(ToolNames.WorkflowSummary));

        json.GetProperty("truncated").GetBoolean().ShouldBeFalse();
        json.GetProperty("scanned").GetInt32().ShouldBe(8);
        var counts = json.GetProperty("counts").EnumerateArray().ToDictionary(
            t => t.GetProperty("type").GetString()!,
            t => t.GetProperty("states").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32()));
        counts["story"].ShouldBe(new Dictionary<string, int> { ["open"] = 2, ["archived"] = 0 });
        counts["task"].ShouldBe(new Dictionary<string, int> { ["backlog"] = 2, ["working"] = 3, ["done"] = 1 });
        json.GetProperty("liveLeases").EnumerateArray().Select(l => l.GetProperty("id").GetString()).Order().ShouldBe(["T1", "T2", "T4"]);
        json.GetProperty("expiredLeases").EnumerateArray().Select(l => l.GetProperty("id").GetString()).ShouldBe(["T5"]);
        var move = json.GetProperty("transitions").EnumerateArray().Single();
        (move.GetProperty("item").GetString(), move.GetProperty("from").GetString(), move.GetProperty("to").GetString())
            .ShouldBe(("T1", "backlog", "working"));
    }

    [Fact]
    public async Task Check_relations_reports_a_dangling_target_and_an_unknown_parent_and_is_clean_otherwise()
    {
        await Seeded();
        await using var server = await Start(role: "qa", actor: "qa-1", operatorProfile: true);
        (await Ok(server.CallAsync(ToolNames.CheckRelations))).GetProperty("findings").GetArrayLength().ShouldBe(0);

        await Seed("D1", "backlog", "task", "ghost", new Dictionary<string, object?>
        {
            [Relations.Key] = Relations.Encode(new Relations(new Dictionary<string, IReadOnlyList<string>> { ["depends-on"] = ["gone", "T2"] })),
        });
        var json = await Ok(server.CallAsync(ToolNames.CheckRelations));

        json.GetProperty("findings").EnumerateArray()
            .Select(f => (f.GetProperty("kind").GetString(), f.GetProperty("item").GetString(), f.GetProperty("target").GetString()))
            .Order().ShouldBe([("dangling-relation", "D1", "gone"), ("unknown-parent", "D1", "ghost")]);
    }

    [Fact]
    public async Task Check_relations_caps_the_scan_and_says_truncated_without_inventing_a_miss()
    {
        await Seeded();
        await using var server = await Start(role: "qa", actor: "qa-1", max: 2, operatorProfile: true);

        var json = await Ok(server.CallAsync(ToolNames.CheckRelations));

        json.GetProperty("truncated").GetBoolean().ShouldBeTrue();
        json.GetProperty("scanned").GetInt32().ShouldBe(2);
        json.GetProperty("findings").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task The_human_inbox_holds_items_waiting_on_the_role_with_their_moves()
    {
        await Seeded();

        var dev = (await _world.Reader.Inbox("dev", "dev-1", 50, Ct)).Value!;
        var qa = (await _world.Reader.Inbox("qa", "qa-1", 50, Ct)).Value!;

        dev.Role.ShouldBe("dev");
        dev.Items.Select(i => i.Id).ShouldBe(["C1", "P", "S", "T1", "T2", "T4"]);
        dev.Items.Single(i => i.Id == "T2").Moves.Select(m => m.Trigger).Order().ShouldBe(["finish", "note"]);
        dev.Items.Single(i => i.Id == "T1").Sections["brief"].ShouldBe("Build the thing");
        qa.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Get_workflow_describes_types_claims_and_moves_and_refuses_a_claiming_role()
    {
        await using var server = await Start(role: "qa", actor: "qa-1");

        var index = await Ok(server.CallAsync(ToolNames.GetWorkflow));
        var outline = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "task" }));
        var full = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "task", ["view"] = "full" }));
        var diagram = await Ok(server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "task", ["view"] = "diagram" }));

        index.GetProperty("types").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order().ShouldBe(["story", "task"]);
        var task = outline.GetProperty("types").EnumerateArray().Single();
        task.GetProperty("states").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ShouldBe(["backlog", "working", "done"]);
        task.GetProperty("claims").EnumerateArray().Single().GetProperty("state").GetString().ShouldBe("backlog");
        task.GetProperty("transitions").EnumerateArray().Select(t => t.GetProperty("trigger").GetString()).Order().ShouldBe(["finish", "note"]);
        full.GetProperty("types")[0].GetProperty("transitions").EnumerateArray()
            .Single(t => t.GetProperty("trigger").GetString() == "finish").GetProperty("guards")[0].GetProperty("name").GetString().ShouldBe("lease-claimed-by");
        diagram.GetProperty("diagrams")[0].GetProperty("mermaid").GetString()!.ShouldContain("backlog --> working: claim");
        (await ErrorCode(server.CallAsync(ToolNames.GetWorkflow, new() { ["type"] = "nope" }))).ShouldBe("not-found");
        await using var dev = await Start();
        (await ErrorCode(dev.CallAsync(ToolNames.GetWorkflow))).ShouldBe("role-denied");
    }

    [Fact]
    public async Task Query_sent_back_follows_the_activitys_log_entry_and_an_activity_without_one_is_unknown()
    {
        var plain = Back(1);
        plain[Activities.Key] = Activities.Encode(new Activities([new ActivityRecord("review-pass", "findings", null, "qa-1", SentBackAt, null, null)]));
        await Seed("R1", "backlog", "task", null, Back(1));
        await Seed("R2", "backlog", "task", null, plain);
        await using var server = await Start();

        var stages = await Ok(server.CallAsync(ToolNames.QueryWorkItems, new() { ["sentBack"] = true, ["groupBy"] = "stage" }));

        stages.GetProperty("counts").EnumerateArray().Select(c => (c.GetProperty("key").GetString(), c.GetProperty("count").GetInt32()))
            .ShouldBe([("unknown", 1), ("working", 1)]);
    }

    // n send-backs, one a day from SentBackAt, each with the log entry the review wrote: working back to backlog.
    private static Dictionary<string, object?> Back(int n)
    {
        var days = Enumerable.Range(0, n).Select(d => SentBackAt.AddDays(d)).ToList();
        return new()
        {
            [Activities.Key] = Activities.Encode(new Activities([.. days.Select((at, i) => new ActivityRecord("review-pass", "findings", null, "qa-1", at, null, null, null, i))])),
            [TransitionLog.Key] = TransitionLog.Encode(new TransitionLog([.. days.Select(at => new LogEntry("review", "working", "backlog", "qa", at.ToUnixTimeMilliseconds(), true, "qa-1", "working"))])),
        };
    }
}
