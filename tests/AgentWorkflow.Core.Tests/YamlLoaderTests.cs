using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Real loader; the happy path runs through a real Engine, InMemoryStateStore and the real ProbeTool child.
public class YamlLoaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Probe = Path.Combine(AppContext.BaseDirectory, "probe",
        OperatingSystem.IsWindows() ? "ProbeTool.exe" : "ProbeTool");

    private static readonly YamlDefinitionLoader Loader = new();

    private static Dictionary<string, object?> Dict(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private const string Header = """
        initial: a
        states: [a, b, done]
        terminal: [done]
        """;

    private static Violation Fails(string yaml, string code, string pathPrefix)
    {
        var r = Loader.Load(yaml);
        r.IsOk.ShouldBeFalse("expected a violation");
        r.Violation!.Code.ShouldBe(code);
        r.Violation.Message.ShouldStartWith(pathPrefix);
        return r.Violation;
    }

    private static LoadedDefinition Loads(string yaml)
    {
        var r = Loader.Load(yaml);
        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        return r.Value!;
    }

    // ---- happy path, end to end ----

    private static string HeadlineYaml(int count) => $$"""
        initial: backlog
        states: [backlog, in-analysis, refactor, in-review]
        commands:
          analyze:
            effect: reads
            exec: '{{Probe.Replace("'", "''")}}'
            args: [print, "{json}"]
            inputs: { json: ".*" }
            json: true
            timeout: 30s
            env: [SystemRoot, DOTNET_ROOT, HOME, PATH]
        moves:
          - { trigger: start, from: backlog, to: in-analysis, roles: [human] }
        actions:
          - name: analysis-route
            from: in-analysis
            on: { event: entered, data: { state: in-analysis } }
            roles: [system]
            before:
              - { command: analyze, inputs: { json: '{"count":{{count}}}' }, as: analysis }
            do:
              - command: transition
                inputs: { to: refactor }
                if: { command: compare, inputs: { left: $analysis.count, op: ">", right: 0 } }
              - command: transition
                inputs: { to: in-review }
                if: { command: compare, inputs: { left: $analysis.count, op: "<=", right: 0 } }
        """;

    [Theory]
    [InlineData(3, "refactor")]
    [InlineData(0, "in-review")]
    public async Task LoadedHeadlineScenarioFiresEndToEnd(int count, string expected)
    {
        var def = Loads(HeadlineYaml(count));
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("i1", "backlog", Dict(), 0));

        var r = await EngineRig.Create(store, def.Registry, def.Actions)
            .Fire(new Event("submit", "i1", "human", Dict(("trigger", "start"))), Ct);

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        r.Value!.Applied.ShouldBe(["start:backlog->in-analysis", "analysis-route"]);
        (await store.Get("i1", Ct))!.State.ShouldBe(expected);
        def.Commands.ShouldHaveSingleItem().Timeout.ShouldBe(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ActionsListExplicitFirstThenLowered()
    {
        var def = Loads(HeadlineYaml(1));
        def.Actions.Select(a => a.Name).ShouldBe(["analysis-route", "start:backlog->in-analysis"]);
        def.Machine.Initial.ShouldBe("backlog");
    }

    // ---- compile features ----

    [Fact]
    public void CommandFieldsAreMapped()
    {
        var def = Loads($$"""
            {{Header}}
            commands:
              c:
                effect: writes
                exec: tool
                args: [x, "{p}"]
                inputs: { p: "[a-z]+" }
                ok-exit: [0, 1]
                json: true
                timeout: 250ms
                env: [PATH]
                max-output: 10
                cwd: some/dir
              d: { effect: reads, exec: tool, timeout: 2m }
            """);
        var c = def.Commands[0];
        (c.Name, c.Effect, c.Executable, c.ProducesJson, c.MaxOutputBytes, c.WorkingDirectory)
            .ShouldBe(("c", Effect.Writes, "tool", true, 10, "some/dir"));
        c.Args.ShouldBe(["x", "{p}"]);
        c.InputPatterns["p"].ShouldBe("[a-z]+");
        c.OkExitCodes.ShouldBe([0, 1]);
        c.Timeout.ShouldBe(TimeSpan.FromMilliseconds(250));
        c.EnvAllow.ShouldBe(["PATH"]);
        var d = def.Commands[1];
        d.Timeout.ShouldBe(TimeSpan.FromMinutes(2));
        d.OkExitCodes.ShouldBe([0]);
        d.ProducesJson.ShouldBeFalse();
        def.Registry.Find("c").IsOk.ShouldBeTrue();
        def.Registry.Find("transition").IsOk.ShouldBeTrue();
    }

    [Fact]
    public void TemplatesFillOmittedKeysAndActionKeysWin()
    {
        var def = Loads($$"""
            {{Header}}
            templates:
              audited:
                roles: [t1]
                do: [ { command: emit, inputs: { event: audited } } ]
            actions:
              - { name: one, uses: audited, from: a, on: { event: ping }, roles: [mine] }
              - { name: two, uses: audited, from: a, on: { event: pong } }
            """);
        var one = def.Actions.Single(a => a.Name == "one");
        one.Roles.ShouldBe(["mine"]);
        one.Do!.ShouldHaveSingleItem().Name.ShouldBe("emit");
        def.Actions.Single(a => a.Name == "two").Roles.ShouldBe(["t1"]);
    }

    [Fact]
    public void RoleSetsAndEveryoneExpand()
    {
        var def = Loads($$"""
            {{Header}}
            role-sets: { devs: [dev, lead] }
            moves:
              - { trigger: go, from: a, to: b, roles: [devs, qa] }
              - { trigger: all, from: b, to: a, roles: [everyone] }
            """);
        def.Machine.Moves[0].Roles.ShouldBe(["dev", "lead", "qa"]);
        def.Machine.Moves[1].Roles.ShouldBe(["dev", "lead", "qa", "system"], ignoreOrder: true);
    }

    [Fact]
    public void FromAllExpandsToNonTerminalStates()
    {
        var def = Loads($$"""
            {{Header}}
            moves: [ { trigger: finish, from: non-terminal, to: done, roles: [x] } ]
            """);
        def.Machine.Moves.Select(m => m.From).ShouldBe(["a", "b"]);
        def.Actions.Select(a => a.Name).ShouldBe(["finish:a->done", "finish:b->done"]);
    }

    [Fact]
    public void ScalarsInInputsAreTyped()
    {
        var def = Loads($$"""
            {{Header}}
            actions:
              - name: t
                from: a
                on: { event: e, data: { n: 5, s: "5", f: true } }
                roles: [x]
                do: [ { command: set-field, inputs: { name: x, value: 1.5 } } ]
            """);
        var a = def.Actions[0];
        a.On.Data!["n"].ShouldBe(5L);
        a.On.Data["s"].ShouldBe("5");
        a.On.Data["f"].ShouldBe(true);
        a.Do![0].Inputs!["value"].ShouldBe(1.5);
    }

    // ---- one test per violation code ----

    [Fact]
    public void YamlSyntax() => Fails("a: [1, 2", "yaml-syntax", "$: ");

    [Fact]
    public void UnknownKey() => Fails($"{Header}\nbogus: 1", "unknown-key", "bogus: ");

    [Fact]
    public void MissingKey() => Fails("initial: a", "missing-key", "$: ");

    [Fact]
    public void InvalidValue() =>
        Fails($"{Header}\nmoves: [ {{ trigger: t, from: a, to: b, roles: [] }} ]", "invalid-value", "moves[0].roles: ");

    [Fact]
    public void DuplicateActionName() =>
        Fails($$"""
            {{Header}}
            actions:
              - { name: x, from: a, on: { event: e }, roles: [r] }
              - { name: x, from: b, on: { event: e }, roles: [r] }
            """, "duplicate-name", "actions[1]: ");

    [Fact]
    public void DuplicateLoweredActionName() =>
        Fails($$"""
            {{Header}}
            moves:
              - { trigger: go, from: a, to: b, roles: [r] }
              - { trigger: go, from: a, to: b, roles: [r] }
            """, "duplicate-name", "moves[1]: ");

    [Fact]
    public void ExplicitNameCollidesWithLowered() =>
        Fails($$"""
            {{Header}}
            moves: [ { trigger: go, from: a, to: b, roles: [r] } ]
            actions: [ { name: "go:a->b", from: a, on: { event: e }, roles: [r] } ]
            """, "duplicate-name", "moves[0]: ");

    [Fact]
    public void UnknownInitialState() =>
        Fails("initial: nope\nstates: [a]", "unknown-state", "initial: ");

    [Fact]
    public void UnknownStateInMove() =>
        Fails($"{Header}\nmoves: [ {{ trigger: t, from: a, to: zzz, roles: [r] }} ]", "unknown-state", "moves[0].to: ");

    [Fact]
    public void UnknownStateInActionFrom() =>
        Fails($"{Header}\nactions: [ {{ name: x, from: zzz, on: {{ event: e }}, roles: [r] }} ]", "unknown-state", "actions[0].from: ");

    [Fact]
    public void UnknownStateInTransitionTarget() =>
        Fails($$"""
            {{Header}}
            actions:
              - { name: x, from: a, on: { event: e }, roles: [r], do: [ { command: transition, inputs: { to: zzz } } ] }
            """, "unknown-state", "actions[0].do[0].inputs.to: ");

    [Fact]
    public void UnknownCommandInCall() =>
        Fails($$"""
            {{Header}}
            actions:
              - { name: x, from: a, on: { event: e }, roles: [r], before: [ { command: ghost } ] }
            """, "unknown-command", "actions[0].before[0].command: ");

    [Fact]
    public void UnknownTemplate() =>
        Fails($"{Header}\nactions: [ {{ name: x, uses: nope, from: a, on: {{ event: e }}, roles: [r] }} ]", "unknown-template", "actions[0].uses: ");

    [Fact]
    public void UnknownRoleSet() =>
        Fails($"{Header}\nmoves: [ {{ trigger: t, from: a, to: b, roles: ['@nope'] }} ]", "unknown-role-set", "moves[0].roles[0]: ");

    [Fact]
    public void TerminalExit() =>
        Fails($"{Header}\nmoves: [ {{ trigger: t, from: done, to: a, roles: [r] }} ]", "terminal-exit", "moves[0].from: ");

    [Fact]
    public void IfNotReads() =>
        Fails($$"""
            {{Header}}
            actions:
              - name: x
                from: a
                on: { event: e }
                roles: [r]
                if: { command: transition, inputs: { to: b } }
            """, "if-not-reads", "actions[0]: ");

    [Fact]
    public void WritesOutsideDo() =>
        Fails($$"""
            {{Header}}
            actions:
              - { name: x, from: a, on: { event: e }, roles: [r], after: [ { command: emit, inputs: { event: z } } ] }
            """, "writes-outside-do", "actions[0]: ");

    [Fact]
    public void ProcessCommandCollidingWithBuiltInIsDuplicateCommand() =>
        Fails($"{Header}\ncommands: {{ transition: {{ effect: reads, exec: x }} }}", "duplicate-command", "commands: ");

    // ---- hostile input ----

    [Fact]
    public void AnchorsAndAliasesRejected()
    {
        Fails($"{Header}\nrole-sets: {{ x: &r [a] , y: *r }}", "invalid-value", "$: ");
        Fails($"{Header}\nrole-sets: {{ x: &r [a] }}", "invalid-value", "$: ");
    }

    [Fact]
    public void DuplicateMapKeyRejected() =>
        Fails("initial: a\ninitial: b\nstates: [a]", "duplicate-name", "$: ");

    [Fact]
    public void OversizedDocumentRejected() =>
        Fails("# " + new string('x', 300 * 1024), "invalid-value", "$: ");

    [Fact]
    public void ExcessiveDepthRejected() =>
        Fails(string.Concat(Enumerable.Repeat("[", 40)) + string.Concat(Enumerable.Repeat("]", 40)), "invalid-value", "$: ");

    [Fact]
    public void BadRegexAndDurationAreInvalidValue()
    {
        Fails($"{Header}\ncommands: {{ c: {{ effect: reads, exec: x, inputs: {{ p: '(' }} }} }}", "invalid-value", "commands.c.inputs.p: ");
        Fails($"{Header}\ncommands: {{ c: {{ effect: reads, exec: x, timeout: 5h }} }}", "invalid-value", "commands.c.timeout: ");
    }

    [Theory]
    [InlineData("")]
    [InlineData("- just a list")]
    public void NonMappingDocumentsAreViolationsNotExceptions(string yaml) =>
        Loader.Load(yaml).IsOk.ShouldBeFalse();
}
