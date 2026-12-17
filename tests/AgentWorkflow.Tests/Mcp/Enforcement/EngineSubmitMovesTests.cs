using System.Text.Json;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Mcp;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Application.Primitives;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;
using AgentWorkflow.Application;

namespace AgentWorkflow.Tests.Mcp.Enforcement;

// The submit result lists the actor's next moves on the new state and says done when none are left.
public sealed class EngineSubmitMovesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-submit-moves").FullName;
    private readonly FileStateStore _store;
    private readonly EngineSubmitFlow _submit;

    private const string Yaml = """
        roles: [dev, qa]
        types:
          task:
            initial: draft
            states:
              draft:
                actions:
                  next: {roles: dev, to: edit}
              edit:
                actions:
                  ship: {roles: dev, to: review}
              review:
                actions:
                  pass: {roles: qa, to: done}
              done: {}
        """;

    private sealed class FixedActor(Actor actor) : IActorContext
    {
        public Actor Actor => actor;
    }

    public EngineSubmitMovesTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        var world = built.Value!;
        _submit = new EngineSubmitFlow(world.Service, world.Claims, new FixedActor(new Actor(new ActorId("dev-1"), new RoleName("dev"))), world.Reader);
        _store.Seed(new ItemSnapshot("T1", "draft", new Dictionary<string, object?> { [HierarchyFields.Type] = "task" }, 0), Ct).GetAwaiter().GetResult();
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static JsonElement Empty() => JsonDocument.Parse("{}").RootElement;

    [Fact]
    public async Task A_submit_lists_the_actors_next_moves_and_is_not_done()
    {
        var result = await _submit.RunAsync("T1", Empty(), "next", dryRun: false, Ct);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.State.ShouldBe("edit");
        result.Value.Moves!.Select(m => (m.Trigger, m.To)).ShouldBe([("ship", "review")]);
        result.Value.Done.ShouldBeNull();
    }

    [Fact]
    public async Task A_submit_that_leaves_the_actor_no_move_is_done()
    {
        await _submit.RunAsync("T1", Empty(), "next", dryRun: false, Ct);

        var result = await _submit.RunAsync("T1", Empty(), "ship", dryRun: false, Ct);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.State.ShouldBe("review");
        result.Value.Moves.ShouldBeEmpty();
        result.Value.Done.ShouldBe(true);
    }

    [Fact]
    public async Task A_dry_run_reports_neither_because_the_item_has_not_moved()
    {
        var result = await _submit.RunAsync("T1", Empty(), "next", dryRun: true, Ct);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.Moves.ShouldBeNull();
        result.Value.Done.ShouldBeNull();
    }
}
