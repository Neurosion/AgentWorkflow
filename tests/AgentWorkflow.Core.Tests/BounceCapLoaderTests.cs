using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Sample 12-bounce-cap: max-entries / min-entries are `if: log-entered / log-reached` calls with a reset-on list.
public sealed class BounceCapLoaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private const string Yaml = """
        initial: backlog
        states: [backlog, in-review, needs-human, done]
        terminal: [done]
        actions:
          - name: submitted
            from: backlog
            on: { event: submit, data: { trigger: submitted } }
            roles: [dev]
            do: [{ command: transition, inputs: { to: in-review } }]
          - name: changes-requested
            from: in-review
            on: { event: submit, data: { trigger: changes-requested } }
            roles: [reviewer]
            if: { command: log-entered, inputs: { state: in-review, max: 3, reset-on: [needs-human] } }
            do: [{ command: transition, inputs: { to: backlog } }]
          - name: escalated
            from: in-review
            on: { event: submit, data: { trigger: escalated } }
            roles: [reviewer]
            if: { command: log-reached, inputs: { state: in-review, min: 3, reset-on: [needs-human] } }
            do: [{ command: transition, inputs: { to: needs-human } }]
          - name: reopened
            from: needs-human
            on: { event: submit, data: { trigger: reopened } }
            roles: [human]
            do: [{ command: transition, inputs: { to: backlog } }]
        """;

    private static Event Submit(string trigger, string role) =>
        new("submit", "t", role, new Dictionary<string, object?> { ["trigger"] = trigger });

    private static async Task Fire(PlanningEngine engine, string trigger, string role)
    {
        var r = await engine.Fire(Submit(trigger, role), Ct);
        r.IsOk.ShouldBeTrue($"{trigger}: {r.Violation?.Message}");
    }

    private static async Task<PlanningEngine> Rig()
    {
        var loaded = new YamlDefinitionLoader([new LogCommands()]).Load(Yaml);
        loaded.IsOk.ShouldBeTrue(loaded.Violation?.Message);
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("t", "backlog", new Dictionary<string, object?>(), 0));
        await Task.CompletedTask;
        return EngineRig.Create(store, loaded.Value!.Registry, loaded.Value.Actions, new EngineOptions(LogClock: new FixedClock()));
    }

    [Fact]
    public async Task Third_review_only_allows_escalation_then_reopen_gives_a_fresh_cap()
    {
        var engine = await Rig();
        for (var i = 0; i < 2; i++)
        {
            await Fire(engine, "submitted", "dev");
            await Fire(engine, "changes-requested", "reviewer");
        }
        await Fire(engine, "submitted", "dev");

        (await engine.Fire(Submit("changes-requested", "reviewer"), Ct)).Violation!.Code.ShouldBe("iterations-exceeded");
        await Fire(engine, "escalated", "reviewer");
        await Fire(engine, "reopened", "human");

        // reset-on needs-human: the count restarts, so escalation is closed again and changes-requested open.
        await Fire(engine, "submitted", "dev");
        (await engine.Fire(Submit("escalated", "reviewer"), Ct)).Violation!.Code.ShouldBe("iterations-exceeded");
        await Fire(engine, "changes-requested", "reviewer");
    }
}
