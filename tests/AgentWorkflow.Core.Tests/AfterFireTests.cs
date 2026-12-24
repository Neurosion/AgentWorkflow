using Shouldly;
namespace AgentWorkflow.Core.Tests;

// `fire: <trigger>` on an `after` step: the command's stdout is submitted as that trigger on the same item, as role `system`, after the commit.
public sealed class AfterFireTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    // `probe-out` returns the next queued stdout; `probe-fail` is a command that exits non-zero.
    private sealed class Source(Queue<string> outputs) : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs()
        {
            yield return new CommandSpec("probe-out", Effect.Reads, null, (_, _) =>
                Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(outputs.Count > 0 ? outputs.Dequeue() : ""))));
            yield return new CommandSpec("probe-fail", Effect.Reads, null, (_, _) =>
                Task.FromResult(Outcome<CommandResult>.Fail("command-failed", "exited 1")));
        }
    }

    private static string Flags(params string[] titles) =>
        "{\"items\":[" + string.Join(",", titles.Select(t => $"{{\"type\":\"flag\",\"title\":\"{t}\",\"category\":\"cleanup-skipped\",\"description\":\"d\"}}")) + "]}";

    private const string Flag = """
          flag:
            initial: open
            states:
              open: {}
        """;

    private static string Workflow(string after, string route = "cleanup-skipped", string routeRole = "system") => $$$$"""
        roles: [dev]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  land:
                    roles: dev
                    to: done
                    after: {{{{after}}}}
              done:
                actions:
                  {{{{route}}}}:
                    roles: {{{{routeRole}}}}
                    output: {children: {items: {types: [flag]}}}
        {{{{Flag}}}}
        """;

    private const string OneFire = "[{command: probe-out, fire: cleanup-skipped}]";

    private static ProductYamlLoader Loader(Queue<string> outputs) =>
        new([new LogCommands(), new PartCommands(), new OutputCommands(), new OutputWriteCommands(new FakeClock()), new EffectCommands(new FakeClock()),
             new LeaseCommands(new FakeClock()), new HierarchyCommands(), new Source(outputs)]);

    private static CombinedDefinition Load(string yaml, Queue<string> outputs)
    {
        var r = Loader(outputs).LoadCombined(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Code + ": " + r.Violation?.Message);
        return r.Value!;
    }

    private static Event Land(string actor = "dev-1") =>
        new("submit", "S", "dev", new Dictionary<string, object?> { ["trigger"] = "land", ["actor"] = actor });

    private static InMemoryStateStore Seeded() =>
        Seeded(new ItemSnapshot("S", "open", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0));

    private static InMemoryStateStore Seeded(ItemSnapshot item)
    {
        var store = new InMemoryStateStore();
        store.Seed(item);
        return store;
    }

    private static async Task<IReadOnlyList<ItemSnapshot>> Flagged(InMemoryStateStore store) =>
        [.. (await store.Find(new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Type] = "flag" }), Ct))];

    private static async Task<(Outcome<FireResult> Result, InMemoryStateStore Store)> Run(string after, params string[] stdout)
    {
        var outputs = new Queue<string>(stdout);
        var def = Load(Workflow(after), outputs);
        var store = Seeded();
        var options = new EngineOptions(LogClock: new FakeClock());
        var engine = EngineRig.Create(store, def.Registry, def.Actions, options);
        return (await engine.Fire(Land(), Ct), store);
    }

    // ---- stdout to follow-up ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n")]
    public async Task F2_blank_stdout_files_nothing_and_is_not_a_failure(string stdout)
    {
        var (result, store) = await Run(OneFire, stdout);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.AfterFailures.ShouldBeEmpty();
        (await Flagged(store)).ShouldBeEmpty();
        (await store.Get("S", Ct))!.Read<TransitionLog>().Value!.Entries.Select(e => e.Action).ShouldBe(["story:open/land"]);
    }

    [Fact]
    public async Task F3_a_call_without_fire_files_nothing_whatever_the_stdout()
    {
        var (result, store) = await Run("[probe-out]", Flags("ignored"));

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.AfterFailures.ShouldBeEmpty();
        (await Flagged(store)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[{\"type\":\"flag\"}]")]
    [InlineData("{\"items\":[]} {\"items\":[]}")]
    [InlineData("{\"items\":[]} trailing")]
    [InlineData("\"just a string\"")]
    [InlineData("{\"items\":[,]}")]
    [InlineData("{\"items\":[]")]
    [InlineData("{items: []}")]
    [InlineData("{\"a\":01}")]
    [InlineData("{\"a\":\"x\ty\"}")]
    [InlineData("{\"a\":\"\\q\"}")]
    public async Task F4_stdout_that_is_not_one_json_object_is_an_after_failure(string stdout)
    {
        var (result, store) = await Run(OneFire, stdout);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        (await store.Get("S", Ct))!.State.ShouldBe("done");
        result.Value!.AfterFailures.Select(f => (f.Command, f.Violation.Code)).ShouldBe([("probe-out", "after-fire-output")]);
        (await Flagged(store)).ShouldBeEmpty();
    }

    [Fact]
    public async Task F1_the_flag_carries_the_parsed_values_and_the_entry_names_system_and_the_causing_actor()
    {
        const string stdout = "  {\"items\":[{\"type\":\"flag\",\"title\":\"a \\\"q\\\" \\\\ \\u00e9 \\n\",\"category\":\"c\",\"description\":\"d\",\"signature\":\"s|1\"}]}\r\n";

        var (result, store) = await Run(OneFire, stdout);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.AfterFailures.ShouldBeEmpty();
        (await Flagged(store)).Single().Id.ShouldBe("S.1");
        var entries = (await store.Get("S", Ct))!.Read<TransitionLog>().Value!.Entries;
        var fired = entries.Single(e => e.Action == "story:done/cleanup-skipped");
        (fired.Actor, fired.ActorName).ShouldBe(("system", "dev-1"));
    }

    [Fact]
    public async Task F5_a_failed_command_files_nothing_and_is_an_after_failure()
    {
        var (result, store) = await Run("[{command: probe-fail, fire: cleanup-skipped}]", Flags("never"));

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.AfterFailures.Select(f => (f.Command, f.Violation.Code)).ShouldBe([("probe-fail", "command-failed")]);
        (await Flagged(store)).ShouldBeEmpty();
    }

    // ---- both paths that run `after` ----

    [Fact]
    public async Task F6_the_fired_flag_is_filed_once_under_the_item_and_unfired_is_empty()
    {
        var (result, store) = await Run(OneFire, Flags("kept S-1.a"));

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        result.Value!.AfterFailures.ShouldBeEmpty();
        var flag = (await Flagged(store)).Single();
        (flag.State, flag.Fields[HierarchyFields.Parent]).ShouldBe(("open", "S"));
        (await store.Get("S", Ct))!.State.ShouldBe("done");
    }

    [Fact]
    public async Task F7_a_refused_follow_up_keeps_the_move_and_names_the_trigger()
    {
        const string decision = "{\"items\":[{\"type\":\"decision\",\"title\":\"x\"}]}";

        var (result, store) = await Run(OneFire, decision);

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        (await store.Get("S", Ct))!.State.ShouldBe("done");
        (await Flagged(store)).ShouldBeEmpty();
        result.Value!.AfterFailures.Select(f => f.Action).ShouldBe(["cleanup-skipped"]);
    }

    [Fact]
    public async Task F10_two_fire_steps_run_in_order_and_a_failing_second_keeps_the_first_flags()
    {
        const string both = "[{command: probe-out, fire: cleanup-skipped}, {command: probe-out, fire: cleanup-skipped}]";

        var (ok, okStore) = await Run(both, Flags("first"), Flags("second"));
        var (bad, badStore) = await Run(both, Flags("first"), "not json");

        ok.Value!.AfterFailures.ShouldBeEmpty();
        (await Flagged(okStore)).Count.ShouldBe(2);
        bad.Value!.AfterFailures.Select(f => f.Violation.Code).ShouldBe(["after-fire-output"]);
        (await Flagged(badStore)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task F12_a_terminal_story_keeps_its_state_and_the_history_actor_is_system()
    {
        var (result, store) = await Run(OneFire, Flags("kept"));

        result.IsOk.ShouldBeTrue(result.Violation?.Message);
        var story = (await store.Get("S", Ct))!;
        story.State.ShouldBe("done");
        var entry = story.Read<TransitionLog>().Value!.Entries.Single(e => e.Action == "story:done/cleanup-skipped");
        (entry.Actor, entry.ActorName).ShouldBe(("system", "dev-1"));
    }

    [Fact]
    public async Task F13_a_non_system_actor_cannot_submit_the_fired_trigger_by_hand()
    {
        var def = Load(Workflow(OneFire), new Queue<string>());
        var store = Seeded(new ItemSnapshot("S", "done", new Dictionary<string, object?> { [HierarchyFields.Type] = "story" }, 0));
        var engine = EngineRig.Create(store, def.Registry, def.Actions, new EngineOptions(LogClock: new FakeClock()));

        var r = await engine.Fire(new Event("submit", "S", "dev", new Dictionary<string, object?> { ["trigger"] = "cleanup-skipped", ["actor"] = "dev-1", ["output"] = new Dictionary<string, object?>() }), Ct);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("role-denied");
    }

    // ---- loader ----

    private static string Refusal(string yaml)
    {
        var r = Loader(new Queue<string>()).LoadCombined(yaml);
        r.IsOk.ShouldBeFalse();
        return r.Violation!.Code;
    }

    [Theory]
    [InlineData("before: [{command: probe-out, fire: cleanup-skipped}]")]
    [InlineData("do: [{command: probe-out, fire: cleanup-skipped}]")]
    [InlineData("if: {fire: cleanup-skipped}")]
    public void F8_fire_outside_an_after_step_is_unsupported(string slot)
    {
        var yaml = Workflow("[probe-out]").Replace("after: [probe-out]", slot);

        Refusal(yaml).ShouldBe("unsupported");
    }

    [Fact]
    public void F8_a_landing_state_without_a_system_action_for_the_trigger_is_no_fire_route()
    {
        var withoutRoute = Workflow(OneFire, route: "other");
        var notSystem = Workflow(OneFire, routeRole: "dev");

        Refusal(withoutRoute).ShouldBe("no-fire-route");
        Refusal(notSystem).ShouldBe("no-fire-route");
    }

    [Fact]
    public void F8_a_fire_step_with_a_route_loads()
    {
        Load(Workflow(OneFire), new Queue<string>()).ShouldNotBeNull();
    }

    private const string Inherited = """
        roles: [dev]
        actions:
          finish:
            roles: dev
            to: {TO}
            after: [{command: probe-out, fire: cleanup-skipped}]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  land: {uses: finish}
                  stop: {uses: finish, to: other}
              done:
                actions:
                  cleanup-skipped: {roles: system}
              other: {OVERRIDE}
        """;

    [Fact]
    public void F9_an_action_inheriting_a_fire_step_through_uses_is_checked_against_its_own_landing_state()
    {
        var yaml = Inherited.Replace("{TO}", "done").Replace("{OVERRIDE}", "{}");
        var overridden = yaml.Replace("stop: {uses: finish, to: other}", "stop: {uses: finish, to: other, after: []}");
        var routed = yaml.Replace("other: {}", "other: {actions: {cleanup-skipped: {roles: system}}}");

        Refusal(yaml).ShouldBe("no-fire-route");
        Load(overridden, new Queue<string>()).ShouldNotBeNull();
        Load(routed, new Queue<string>()).ShouldNotBeNull();
    }
}
