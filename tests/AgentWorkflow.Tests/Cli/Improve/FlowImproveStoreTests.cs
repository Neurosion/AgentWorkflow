using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;
using static AgentWorkflow.Tests.Cli.Improve.ImproveFixtures;

namespace AgentWorkflow.Tests.Cli.Improve;

// The store port and the intake run over the real engine: a workflow file, a FileStateStore, the flows an agent's tools call.
public sealed class FlowImproveStoreTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Yaml = """
        roles: [improver, human]
        label: title
        actions:
          file-improvement:
            roles: improver
            output: {schema: improvement.json, children: {items: {types: [improvement]}}}
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          signature: {type: string, title: Signature}
          baseline: {type: string, title: Baseline}
          evidence: {type: string, title: Evidence}
          size: {type: integer, title: Size}
          notes: {type: string, contentMediaType: text/plain, title: Notes}

        types:
          epic:
            root: {id-prefix: EPIC-, id-width: 2}
            initial: open
            states:
              open:
                actions:
                  file-improvement:
          improvement:
            initial: backlog
            states:
              backlog: {}
          flag:
            initial: open
            states:
              open:
                actions:
                  resolve: {roles: improver, to: resolved}
              resolved: {}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-improve-store").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;
    private readonly FlowImproveStore _improve;

    public FlowImproveStoreTests()
    {
        File.WriteAllText(Path.Combine(_dir, "improvement.json"), """{"type":"object","additionalProperties":false,"required":["items"],"properties":{"items":{"type":"array","items":{"type":"object"}}}}""");
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Message);
        _world = built.Value!;
        _improve = FlowImproveStore.For(built.Value!, "improver", "improve-1", new ReportingOptions());
        Seed("EPIC-01", "open", "epic").GetAwaiter().GetResult();
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private Task Seed(string id, string state, string type, string? parent = null, string? signature = null)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = type, ["title"] = id };
        if (parent is not null) fields[HierarchyFields.Parent] = parent;
        if (signature is not null) fields["signature"] = signature;
        return _store.Seed(new ItemSnapshot(id, state, fields, 0), Ct);
    }

    [Fact]
    public async Task Query_lists_the_items_of_a_type_in_a_state()
    {
        await Seed("F-1", "open", "flag", "EPIC-01");
        await Seed("F-2", "resolved", "flag", "EPIC-01");

        var open = await _improve.QueryAsync(new ItemQuery("flag", "open"), Ct);

        open.IsOk.ShouldBeTrue(open.Violation?.Message);
        open.Value!.Select(r => r.Id).ShouldBe(["F-1"]);
        open.Value![0].Parent.ShouldBe("EPIC-01");
    }

    [Fact]
    public async Task Query_matches_a_part_against_a_whole_text_pattern()
    {
        await Seed("F-1", "open", "flag", "EPIC-01", "a|b|c");
        await Seed("F-2", "open", "flag", "EPIC-01", "a|b|d");

        var found = await _improve.QueryAsync(new ItemQuery("flag", null, null, ("signature", Signatures.ExactMatchPattern("a|b|c"))), Ct);

        found.IsOk.ShouldBeTrue(found.Violation?.Message);
        found.Value!.Select(r => r.Id).ShouldBe(["F-1"]);
    }

    [Fact]
    public async Task A_capped_query_fails_naming_the_setting_instead_of_returning_a_short_list()
    {
        await Seed("F-1", "open", "flag", "EPIC-01");
        await Seed("F-2", "open", "flag", "EPIC-01");
        var capped = FlowImproveStore.For(_world, "improver", "improve-1", new ReportingOptions { MaxItems = 1 });

        var found = await capped.QueryAsync(new ItemQuery("flag", "open"), Ct);

        found.IsOk.ShouldBeFalse();
        found.Violation!.Message.ShouldContain("Reporting:MaxItems");
    }

    [Fact]
    public async Task Send_backs_over_the_cap_fail_naming_the_setting()
    {
        await Seed("F-1", "open", "flag", "EPIC-01");
        await Seed("F-2", "open", "flag", "EPIC-01");
        var capped = FlowImproveStore.For(_world, "improver", "improve-1", new ReportingOptions { MaxItems = 1 });

        var counted = await capped.SendBacksAsync(new TimeWindow(), "flag", ["F-1", "F-2"], Ct);

        counted.IsOk.ShouldBeFalse();
        counted.Violation!.Message.ShouldContain("Reporting:MaxItems");
    }

    [Fact]
    public async Task Items_with_no_send_backs_count_zero()
    {
        await Seed("F-1", "open", "flag", "EPIC-01");

        var counted = await _improve.SendBacksAsync(new TimeWindow(), "flag", ["F-1"], Ct);

        counted.IsOk.ShouldBeTrue(counted.Violation?.Message);
        counted.Value!.ByItem["F-1"].ShouldBe(0);
    }

    [Fact]
    public async Task Get_reports_the_state_and_only_the_moves_the_identity_may_fire()
    {
        await Seed("F-1", "open", "flag", "EPIC-01");

        var item = await _improve.GetAsync("F-1", Ct);

        item.IsOk.ShouldBeTrue(item.Violation?.Message);
        item.Value!.State.ShouldBe("open");
        item.Value.PermittedTriggers.ShouldBe(["resolve"]);
    }

    [Fact]
    public async Task Get_of_an_unknown_item_is_not_found()
    {
        var item = await _improve.GetAsync("NOPE-1", Ct);

        item.IsOk.ShouldBeFalse();
        item.Violation!.Code.ShouldBe(ViolationCode.NotFound);
    }

    [Fact]
    public async Task Part_returns_the_stored_text_and_empty_when_unset()
    {
        await Seed("F-1", "open", "flag", "EPIC-01", "a|b|c");
        await Seed("F-2", "open", "flag", "EPIC-01");

        (await _improve.PartAsync("F-1", "signature", Ct)).Value.ShouldBe("a|b|c");
        (await _improve.PartAsync("F-2", "signature", Ct)).Value.ShouldBe("");
        (await _improve.PartAsync("MISSING", "signature", Ct)).Violation!.Code.ShouldBe(ViolationCode.NotFound);
    }

    [Theory]
    [InlineData("notes")]
    [InlineData("undeclared")]
    public async Task A_section_or_undeclared_part_is_unreadable_not_empty(string part)
    {
        await Seed("F-1", "open", "flag", "EPIC-01", "a|b|c");

        var read = await _improve.PartAsync("F-1", part, Ct);

        read.IsOk.ShouldBeFalse();
        read.Violation!.Code.ShouldBe(StoreCodes.PartUnreadable);
    }

    [Fact]
    public async Task A_part_holding_something_other_than_text_is_unreadable_not_a_store_failure()
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "flag", ["title"] = "F-N", ["size"] = 7L, [HierarchyFields.Parent] = "EPIC-01" };
        await _store.Seed(new ItemSnapshot("F-N", "open", fields, 0), Ct);

        var part = await _improve.PartAsync("F-N", "size", Ct);

        part.IsOk.ShouldBeFalse();
        part.Violation!.Code.ShouldBe(StoreCodes.PartUnreadable);
    }

    [Fact]
    public async Task Fire_moves_the_item_and_the_move_shows_in_its_history()
    {
        await Seed("F-1", "open", "flag", "EPIC-01");

        var state = await _improve.FireAsync("F-1", "resolve", Ct);
        var history = await _improve.HistoryAsync("F-1", new TimeWindow(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)), Ct);

        state.Value.ShouldBe("resolved");
        history.IsOk.ShouldBeTrue(history.Violation?.Message);
        history.Value!.ShouldContain(h => h.From == "open" && h.To == "resolved" && h.Role == "improver");
    }

    [Fact]
    public async Task Fire_of_a_move_the_state_does_not_offer_is_refused()
    {
        await Seed("F-1", "resolved", "flag", "EPIC-01");

        var state = await _improve.FireAsync("F-1", "resolve", Ct);

        state.IsOk.ShouldBeFalse();
    }

    [Fact]
    public async Task File_creates_a_child_of_the_parent_holding_the_parts()
    {
        var entry = new NewItem("improvement", new Dictionary<string, string> { ["title"] = "Improve: a|b|c", ["signature"] = "a|b|c", ["evidence"] = "F-1\nF-2" });

        var filed = await _improve.FileAsync("EPIC-01", "file-improvement", "items", entry, Ct);

        filed.IsOk.ShouldBeTrue(filed.Violation?.Message);
        var id = filed.Value!.Single();
        var stored = (await _store.Get(id, Ct))!;
        stored.Fields[HierarchyFields.Type].ShouldBe("improvement");
        stored.Fields[HierarchyFields.Parent].ShouldBe("EPIC-01");
        (await _improve.PartAsync(id, "evidence", Ct)).Value.ShouldBe("F-1\nF-2");
        (await _improve.PartAsync(id, "signature", Ct)).Value.ShouldBe("a|b|c");
    }

    [Fact]
    public async Task Intake_files_one_improvement_resolves_the_evidence_and_a_rerun_adds_nothing()
    {
        await Seed("F-1", "open", "flag", "EPIC-01", "A | B | C");
        await Seed("F-2", "open", "flag", "EPIC-01", "a|b|c");
        await Seed("F-3", "open", "flag", "EPIC-01", "x|y|z");
        var options = Options(flagsPerSignature: 2);
        options.Intake.Anchor = new AnchorOptions { Item = "EPIC-01", Trigger = "file-improvement", ChildrenProperty = "items" };
        var retry = new ImproveRetry(new FireRetryOptions { RetryCount = 1, BaseDelay = TimeSpan.FromMilliseconds(1) }, (_, _) => Task.CompletedTask);

        var first = await Intake.RunAsync(_improve, options, Now, retry, Ct);
        var second = await Intake.RunAsync(_improve, options, Now, retry, Ct);

        first.IsOk.ShouldBeTrue(first.Violation?.Message);
        first.Value!.Filed.Single().Signature.ShouldBe("a|b|c");
        var improvements = await _improve.QueryAsync(new ItemQuery("improvement", null), Ct);
        improvements.Value!.Count.ShouldBe(1);
        (await _improve.GetAsync("F-1", Ct)).Value!.State.ShouldBe("resolved");
        (await _improve.GetAsync("F-2", Ct)).Value!.State.ShouldBe("resolved");
        (await _improve.GetAsync("F-3", Ct)).Value!.State.ShouldBe("open");
        second.IsOk.ShouldBeTrue(second.Violation?.Message);
        second.Value!.Filed.ShouldBeEmpty();
    }

    // Flags that are still open when the next run starts: the improvement exists, so they are absorbed, never filed again.
    [Fact]
    public async Task New_open_flags_with_a_filed_signature_are_absorbed_and_no_second_improvement_is_filed()
    {
        await Seed("F-1", "open", "flag", "EPIC-01", "a|b|c");
        await Seed("F-2", "open", "flag", "EPIC-01", "a|b|c");
        var options = Options(flagsPerSignature: 2);
        options.Intake.Anchor = new AnchorOptions { Item = "EPIC-01", Trigger = "file-improvement", ChildrenProperty = "items" };
        var retry = new ImproveRetry(new FireRetryOptions { RetryCount = 1, BaseDelay = TimeSpan.FromMilliseconds(1) }, (_, _) => Task.CompletedTask);
        await Intake.RunAsync(_improve, options, Now, retry, Ct);
        await Seed("F-3", "open", "flag", "EPIC-01", "a|b|c");
        await Seed("F-4", "open", "flag", "EPIC-01", "a|b|c");

        var second = await Intake.RunAsync(_improve, options, Now, retry, Ct);

        second.IsOk.ShouldBeTrue(second.Violation?.Message);
        second.Value!.Filed.ShouldBeEmpty();
        second.Value.Absorbed.Single().Resolved.ShouldBe(["F-3", "F-4"]);
        (await _improve.QueryAsync(new ItemQuery("improvement"), Ct)).Value!.Count.ShouldBe(1);
        (await _improve.GetAsync("F-3", Ct)).Value!.State.ShouldBe("resolved");
    }
}
