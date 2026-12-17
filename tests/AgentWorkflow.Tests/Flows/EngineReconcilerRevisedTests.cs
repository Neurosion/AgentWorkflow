using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// The reconciler judges a log of legacy `revised` self-loops (written by the removed revise-by-id path) through get_item's read path.
public sealed class EngineReconcilerRevisedTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-reconcile-revised").FullName;
    private readonly FileStateStore _store;
    private readonly EngineWorld _world;

    private const string Yaml = """
        roles: [dev]
        label: title
        parts:
          title: {type: string}
        types:
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  claim: {roles: dev, to: working}
              working:
                actions:
                  finish: {roles: dev, to: done}
              done: {}
        """;

    public EngineReconcilerRevisedTests()
    {
        File.WriteAllText(Path.Combine(_dir, "workflow.yaml"), Yaml);
        _store = new FileStateStore(Path.Combine(_dir, "items"));
        var built = EngineWorld.Build(_store, _store, new FilePlanLog(Path.Combine(_dir, "plans")), Path.Combine(_dir, "workflow.yaml"), workflowId: "default");
        built.IsOk.ShouldBeTrue(built.Violation?.Code + ": " + built.Violation?.Message);
        _world = built.Value!;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // Stores written by the removed revise-by-id path hold self-loop entries of this name.
    private const string LegacyRevision = "revised";

    private static LogEntry Revised(string state) => new(LegacyRevision, state, state, "architect", 1, false, "arch-1", "");

    private static LogEntry Claim => new("task:claim:backlog->working", "backlog", "working", "dev", 2, true, "dev-1", "");

    private async Task<IReadOnlyList<(string Code, string Message)>> Blocking(string state, params LogEntry[] entries) =>
        (await Reconciled(state, entries)).Blocking;

    private async Task<(IReadOnlyList<(string Code, string Message)> Blocking, IReadOnlyList<(string Code, string Message)> Warnings)> Reconciled(string state, LogEntry[] entries)
    {
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = "task", [TransitionLog.Key] = TransitionLog.Encode(new TransitionLog(entries)) };
        (await _store.Seed(new ItemSnapshot("T1", state, fields, 0), Ct)).IsOk.ShouldBeTrue();
        var view = await _world.Reader.GetItem("T1", false, null, null, "dev", "dev-1", Ct);
        view.IsOk.ShouldBeTrue(view.Violation?.Message);
        return ([.. view.Value!.Reconcile.Blocking.Select(b => (b.Code, b.Message))], [.. view.Value.Reconcile.Warnings.Select(b => (b.Code, b.Message))]);
    }

    [Fact]
    public async Task Revised_self_loops_before_and_after_a_declared_move_are_a_valid_history()
    {
        var blocking = await Blocking("working", Revised("backlog"), Revised("backlog"), Claim, Revised("working"));

        blocking.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_revised_entry_that_changes_state_is_not_a_declared_move()
    {
        var moved = new LogEntry(LegacyRevision, "backlog", "working", "architect", 1, false, "arch-1", "");

        var (blocking, warnings) = await Reconciled("working", [moved]);

        blocking.ShouldBeEmpty();
        warnings.ShouldBe([("undeclared-move", "History step 0 (backlog -> working) used move 'revised', which the definition no longer declares.")]);
    }

    [Fact]
    public async Task A_revised_entry_that_does_not_continue_the_previous_step_breaks_the_chain()
    {
        var blocking = await Blocking("working", Claim, Revised("backlog"));

        blocking.ShouldBe([
            ("unreachable-state", "Last transition ends at 'backlog' but state is 'working'."),
            ("unreachable-state", "History step 1 starts at 'backlog' but step 0 ended at 'working'."),
        ]);
    }

    [Fact]
    public async Task An_undeclared_self_loop_with_another_name_is_still_reported()
    {
        var loop = new LogEntry("task-edited", "backlog", "backlog", "architect", 1, false, "arch-1", "");

        var (blocking, warnings) = await Reconciled("backlog", [loop]);

        blocking.ShouldBeEmpty();
        warnings.ShouldBe([("undeclared-move", "History step 0 (backlog -> backlog) used move 'task-edited', which the definition no longer declares.")]);
    }
}
