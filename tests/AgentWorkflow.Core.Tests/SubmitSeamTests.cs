using Shouldly;
namespace AgentWorkflow.Core.Tests;

// What a host needs from a submit without reading the store back: the state changes and created ids of the run, a preview that
// writes nothing, and what each available move asks the caller to send.
public sealed class SubmitSeamTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _schemas = Directory.CreateTempSubdirectory("schemas").FullName;

    public SubmitSeamTests() => File.WriteAllText(Path.Combine(_schemas, "plan.json"), """{"type":"object","required":["items"],"additionalProperties":false,"properties":{"items":{"type":"array"},"summary":{"type":"string"}}}""");

    public void Dispose() => Directory.Delete(_schemas, true);

    private const string Yaml = """
        roles: [dev]
        label: title
        parts:
          title: {type: string, pattern: "\\S", title: Title}
          summary: {type: string, contentMediaType: text/plain, title: Summary}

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
              planned: {}
          task:
            initial: backlog
            states:
              backlog: {}
        """;

    private (WorkflowService Service, InMemoryStateStore Store, PlanningEngine Engine) World()
    {
        var clock = new SystemClock();
        var def = new ProductYamlLoader([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(clock), new EffectCommands(clock),
            new LeaseCommands(clock), new HierarchyCommands(), new ActivityCriteriaCommands(clock)], schemaRoot: _schemas).LoadCombined(Yaml).Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("S", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions);
        return (new WorkflowService(engine, store, new Dispatcher(engine, store), ClaimRoutes.For(def.Actions)), store, engine);
    }

    private static Dictionary<string, object?> Output(params string[] keys) => new()
    {
        ["items"] = keys.Select(k => (object?)new Dictionary<string, object?> { ["key"] = k, ["title"] = k, ["type"] = "task" }).ToList(),
    };

    [Fact]
    public async Task A_submit_reports_the_state_changes_and_created_ids_of_its_run()
    {
        var (service, store, _) = World();

        var r = await service.Submit("S", "dev", "alice", "plan", Output("a", "b"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Changes.ShouldBe([new StateChange("S", "open", "planned")]);
        r.Value.Created.ShouldBe(["S.a", "S.b"], ignoreOrder: true);
        (await store.Get("S.a", Ct))!.State.ShouldBe("backlog");
    }

    [Fact]
    public async Task A_preview_reports_the_same_without_writing()
    {
        var (service, store, _) = World();

        var r = await service.Preview("S", "dev", "alice", "plan", Output("a"), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Changes.ShouldBe([new StateChange("S", "open", "planned")]);
        r.Value.Created.ShouldBe(["S.a"]);
        (await store.Get("S", Ct))!.State.ShouldBe("open");
        (await store.Get("S.a", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task A_preview_of_a_refused_submit_returns_the_violation()
    {
        var (service, store, _) = World();

        var r = await service.Preview("S", "dev", "alice", "plan", new Dictionary<string, object?>(), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("schema-invalid");
        (await store.Get("S", Ct))!.State.ShouldBe("open");
    }

    [Fact]
    public async Task An_available_move_lists_the_fields_schema_binds_and_move_data_it_asks_for()
    {
        var (service, _, _) = World();

        var move = (await service.GetItem("S", "dev", "alice", Ct)).Value!.Moves.Single();

        move.Requires.ShouldNotBeNull();
        move.Requires.Fields.ShouldBe(["items"]);
        move.Requires.Binds.ShouldBe([new MoveBind("summary", "summary", "replace")]);
        move.Requires.MoveData.ShouldBe(["items"]);
        move.Requires.Schema!["type"].ShouldBe("object");
    }

    [Fact]
    public async Task A_move_that_asks_for_nothing_has_no_requirements()
    {
        var (service, store, _) = World();
        store.Seed(new ItemSnapshot("T", "planned", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0));

        (await service.GetItem("T", "dev", "alice", Ct)).Value!.Moves.ShouldBeEmpty();
    }
}
