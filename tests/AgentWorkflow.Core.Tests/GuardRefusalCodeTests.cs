using Shouldly;
namespace AgentWorkflow.Core.Tests;

// TC-C1..C5, C7: a refused guard names itself; no catch-all code for a refused guard.
public sealed class GuardRefusalCodeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CodedGuard(string? code) : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs()
        {
            yield return new CommandSpec("test-coded", Effect.Reads, null,
                (_, _) => Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(false, "nope", code))));
            yield return new CommandSpec("test-registered", Effect.Reads, null,
                (_, _) => Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(false, "nope"))), RefusalCode: "registered-code");
        }
    }

    private static PlanningEngine Rig(string guard, string? resultCode = null) => Rig([guard], resultCode);

    private static PlanningEngine Rig(string[] guards, string? resultCode = null)
    {
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("a", "todo", new Dictionary<string, object?>(), 0));
        ActionDefinition[] actions =
        [
            new("go", "todo", new EventMatch("go"), ["dev"], [.. guards.Select(g => new CommandCall(g, new Dictionary<string, object?>()))], null,
                [new CommandCall("transition", new Dictionary<string, object?> { ["to"] = "done" })], null),
        ];
        var registry = CommandRegistry.Build([new BuiltIns(), new CodedGuard(resultCode)]).Value!;
        return EngineRig.Create(store, registry, actions);
    }

    [Fact]
    public void TC_C1_every_mapped_guard_has_its_own_kebab_case_code()
    {
        GuardCodes.Names.ShouldNotBeEmpty();
        foreach (var name in GuardCodes.Names)
        {
            var code = GuardCodes.For(name);
            code.ShouldNotBe(ViolationCode.GuardFailed, name);
            ViolationCode.WellKnown.ShouldContain(code, name);
        }
    }

    // Every check the loader injects or an `if:` key lowers to has its own code; only these fall back to guard-failed (effects that refuse, or invariants with their own codes).
    private static readonly string[] FallbackOk = ["resolve-activities", "resolve-cited", "lease-take", "acyclic", "cascade-limit"];

    [Fact]
    public void TC_C1b_every_loader_check_has_a_table_entry_except_the_documented_fallbacks()
    {
        var names = ProductYamlLoader.GuardConditions.Values.Concat(ProductYamlLoader.InjectedConditions.Values).SelectMany(v => v).Distinct().ToList();

        names.Where(n => !FallbackOk.Contains(n)).ShouldAllBe(n => GuardCodes.Names.Contains(n));
    }

    [Fact]
    public void TC_C2_an_unmapped_command_falls_back_to_guard_failed() =>
        GuardCodes.For("never-heard-of-it").ShouldBe(ViolationCode.GuardFailed);

    [Fact]
    public async Task TC_C3_a_false_guard_is_a_refusal_with_the_message_and_flag()
    {
        var refused = (await Rig("test-registered").Fire(new Event("go", "a", "dev", new Dictionary<string, object?>()), Ct)).Violation!;

        refused.Code.ShouldBe("registered-code");
        refused.Refusal.ShouldBeTrue();
        refused.Message.ShouldContain("test-registered");
    }

    [Fact]
    public async Task TC_C5_a_command_result_code_overrides_the_table()
    {
        var refused = (await Rig("test-coded", "custom-code").Fire(new Event("go", "a", "dev", new Dictionary<string, object?>()), Ct)).Violation!;

        refused.Code.ShouldBe("custom-code");
    }

    // Refusing guard commands: a catalog that names no code is not loadable as a guard; `refusal-code` is read and checked.
    private static Outcome<CatalogCommandSource> Catalog(string extra) =>
        CatalogCommandSource.Parse($"""
            commands:
              lint:
                read-only: true
                executable: git
                {extra}
            """, new HostLayout(""));

    [Fact]
    public void TC_C5_catalog_refusal_code_is_parsed_onto_the_spec()
    {
        Catalog("refusal-code: lint-failed").Value!.Specs().Single().RefusalCode.ShouldBe("lint-failed");
        Catalog("").Value!.Specs().Single().RefusalCode.ShouldBeNull();
    }

    [Fact]
    public void TC_C5_a_malformed_refusal_code_is_refused_with_its_path()
    {
        var r = Catalog("refusal-code: Lint_Failed");

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain("commands.lint.refusal-code");
    }

    [Fact]
    public void TC_C5_a_guard_naming_a_catalog_command_without_refusal_code_fails_the_load()
    {
        var action = new ActionDefinition("go", "todo", new EventMatch("go"), ["dev"], [new CommandCall("lint", new Dictionary<string, object?>())], null, [], null);
        var bare = CommandRegistry.Build([new BuiltIns(), Catalog("").Value!]).Value!;
        var coded = CommandRegistry.Build([new BuiltIns(), Catalog("refusal-code: lint-failed").Value!]).Value!;

        ActionChecker.Check(action, bare)!.Code.ShouldBe("missing-refusal-code");
        ActionChecker.Check(action, coded).ShouldBeNull();
    }

    [Fact]
    public async Task TC_C2_explain_blockers_and_the_submit_refusal_carry_the_same_code()
    {
        var engine = Rig("test-registered");

        var blocker = (await engine.Explain("a", "dev", new Dictionary<string, object?>(), Ct)).Value!.Single().Blockers.Single();
        var refused = (await engine.Fire(new Event("go", "a", "dev", new Dictionary<string, object?>()), Ct)).Violation!;

        blocker.Code.ShouldBe(refused.Code);
        blocker.Refusal.ShouldBeTrue();
    }

    [Fact]
    public async Task TC_C3_several_failing_guards_give_the_first_code_and_a_message_naming_all()
    {
        var engine = Rig(["test-registered", "test-coded"], "second-code");

        var refused = (await engine.Fire(new Event("go", "a", "dev", new Dictionary<string, object?>()), Ct)).Violation!;

        refused.Code.ShouldBe("registered-code");
        refused.Message.ShouldContain("test-registered");
        refused.Message.ShouldContain("test-coded");
    }

    [Fact]
    public async Task TC_C7_no_action_is_not_a_refusal()
    {
        var engine = Rig("test-coded");
        var denied = (await engine.Fire(new Event("go", "a", "stranger", new Dictionary<string, object?>()), Ct)).Violation!;
        var none = (await engine.Fire(new Event("unknown", "a", "dev", new Dictionary<string, object?>()), Ct)).Violation!;

        denied.Code.ShouldBe("no-action");
        denied.Refusal.ShouldBeFalse();
        none.Code.ShouldBe("no-action");
        none.Refusal.ShouldBeFalse();
    }
}
