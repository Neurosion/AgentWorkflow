using Shouldly;
namespace AgentWorkflow.Core.Tests;

// AGENTWF-US-287: every reader that took null for "missing" reports the read violation instead: the settle rollup, the plan lease,
// rollback, roll-forward, per-item tokens and the overlay each name the true cause, never unknown-item, plan-stale or modified-since-apply.
public sealed class ItemReadErrorExecutorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Fields(string type, string? parent = null)
    {
        var f = new Dictionary<string, object?> { [HierarchyFields.Type] = type };
        if (parent is not null) f[HierarchyFields.Parent] = parent;
        return f;
    }

    private static (InMemoryStateStore Inner, ReadFaultStore Store, ItemSnapshot A) Seeded(params string[] faulty)
    {
        var inner = new InMemoryStateStore();
        var a = new ItemSnapshot("a", "open", new Dictionary<string, object?> { ["n"] = 1L }, 0);
        inner.Seed(a);
        return (inner, new ReadFaultStore(inner, faulty), a);
    }

    private static Plan PlanOf(ItemSnapshot item, PlannedStep step, string id = "p1") =>
        new(id, [step], [new PreImage(item.Id, item)], [new ReadEntry(item.Id, item.Token)], [], [], []);

    private static PlannedStep Move(ItemSnapshot item) => new(item.Id, item.Token, [new SetState("done")]);

    private sealed class Failing : IPlanExecutor<Plan>
    {
        public int Calls { get; private set; }

        public Task<Outcome<ExecResult>> Execute(Plan plan, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Outcome<ExecResult>.Fail("apply-failed", "inner failed"));
        }
    }

    private const string Rollup = """
        roles: [dev]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  review-ready:
                    roles: system
                    to: in-review
                    on: child-settled
                    if: {children: {type: task, all-in: [done], min: 1}}
              in-review: {}
          task:
            initial: backlog
            states:
              backlog:
                actions:
                  finish: {roles: dev, to: done}
              done: {}
        """;

    [Fact]
    public async Task A_settle_that_cannot_read_the_parent_reports_the_read_error()
    {
        var loaded = new ProductYamlLoader([new LogCommands(), new HierarchyCommands()]).LoadCombined(Rollup);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Code + ": " + loaded.Violation?.Message);
        var inner = new InMemoryStateStore();
        inner.Seed(new ItemSnapshot("S", "open", Fields("story"), 0));
        inner.Seed(new ItemSnapshot("S.1", "backlog", Fields("task", "S"), 0));
        var store = new ReadFaultStore(inner, "S");
        var engine = EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions);

        var fired = await engine.Fire(new Event("submit", "S.1", "dev", new Dictionary<string, object?> { ["trigger"] = "finish", ["actor"] = "dev" }), Ct);

        fired.IsOk.ShouldBeFalse();
        fired.Violation!.Code.ShouldBe("obsidian-error");
        (await inner.Get("S.1", Ct))!.State.ShouldBe("backlog");
    }

    [Fact]
    public async Task Rollback_reports_a_read_error_not_modified_since_apply()
    {
        var (_, store, a) = Seeded("a");
        var plan = PlanOf(a, Move(a));
        var log = new InMemoryPlanLog();
        (await log.Begin(plan.PlanId, plan, plan, plan, Ct)).IsOk.ShouldBeTrue();
        (await log.Applied(plan.PlanId, new LogApplied("a", 1), Ct)).IsOk.ShouldBeTrue();

        var result = await new RollbackExecutor<Plan>(new Failing(), store, store, null, log).Execute(plan, Ct);

        result.Violation!.Code.ShouldBe("rollback-incomplete");
        result.Violation.Message.ShouldContain("read-failed a: obsidian-error: boom");
        result.Violation.Message.ShouldNotContain("modified-since-apply");
    }

    [Fact]
    public async Task Roll_forward_adopt_reports_a_read_error()
    {
        var (_, store, a) = Seeded("a");
        var plan = PlanOf(a, Move(a));
        var log = new InMemoryPlanLog();
        (await log.Begin(plan.PlanId, plan, plan, plan, Ct)).IsOk.ShouldBeTrue();

        var result = await new RollForwardExecutor<Plan>(store, log).Execute(plan, Ct);

        result.Violation!.Code.ShouldBe("obsidian-error");
    }

    [Fact]
    public async Task Roll_forward_create_reports_a_read_error_not_item_exists()
    {
        var inner = new InMemoryStateStore();
        inner.Seed(new ItemSnapshot("c", "new", Fields("task"), 0));
        var store = new ReadFaultStore(inner, "c");
        var step = new PlannedStep("c", 0, [new CreateItem("c", "new", Fields("task"))]);
        var plan = new Plan("p1", [step], [new PreImage("c", null)], [], [], [], []);

        var result = await new RollForwardExecutor<Plan>(store, new InMemoryPlanLog(), new ExecutorOptions(MaxAttempts: 1)).Execute(plan, Ct);

        result.IsOk.ShouldBeFalse();
        result.Violation!.Message.ShouldContain("obsidian-error");
        result.Violation.Message.ShouldNotContain("item-exists");
    }

    [Fact]
    public async Task Per_item_tokens_throw_the_read_error_instead_of_dropping_the_id()
    {
        var (_, store, _) = Seeded("a");

        var thrown = await Should.ThrowAsync<ItemIndexUnavailableException>(() => new PerItemTokens(store).Tokens(["a"], Ct));

        thrown.Violation.Code.ShouldBe("obsidian-error");
    }

    [Fact]
    public async Task A_plan_lease_that_cannot_read_a_target_reports_the_read_error_and_never_runs_the_plan()
    {
        var (_, store, a) = Seeded("a");
        var inner = new Failing();
        var lease = new PlanLeaseExecutor<Plan>(inner, store, (p, steps, reads, images) => p with { Steps = [.. steps], Reads = [.. reads], PreImages = [.. images] });

        var result = await lease.Execute(PlanOf(a, Move(a)), Ct);

        result.Violation!.Code.ShouldBe("obsidian-error");
        inner.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task The_overlay_reports_a_read_error_for_apply_and_create_not_unknown_or_exists()
    {
        var (_, store, _) = Seeded("a");
        var overlay = new OverlayStore(store);

        var applied = await overlay.Apply("a", 0, [new SetState("done")], Ct);
        var created = await overlay.Create(new ItemSnapshot("a", "open", Fields("task"), 0), Ct);

        applied.Violation!.Code.ShouldBe("obsidian-error");
        created.Violation!.Code.ShouldBe("obsidian-error");
    }
}
