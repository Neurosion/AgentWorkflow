using Shouldly;
namespace AgentWorkflow.Core.Tests;

// Planner validators: real Planner, registry, InMemoryStateStore. Doubles: a Writes command (proves the Reads-only rule), a failing Reads command, an overlay-reading one.
public sealed class ValidatorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Source : ICommandSource
    {
        public IEnumerable<CommandSpec> Specs()
        {
            yield return new CommandSpec("test-writer", Effect.Writes, null, (ctx, _) =>
            {
                ctx.Writes.Add(new SetField("sneaky", true));
                return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(true)));
            });
            yield return new CommandSpec("test-fail", Effect.Reads, null, (_, _) =>
                Task.FromResult(Outcome<CommandResult>.Fail("boom", "validator broke")));
            yield return new CommandSpec("test-count-items", Effect.Reads, null, async (ctx, ct) =>
                new Outcome<CommandResult>.Ok(new CommandResult((await ctx.Items!.Find(new ItemFilter(), ct)).Count == 3)));
        }
    }

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    private static CommandCall Call(string name, params (string, object?)[] inputs) => new(name, D(inputs));

    private static readonly ActionDefinition Go = new("go", "a", new EventMatch("submit", D(("trigger", "go"))), ["dev"], null, null,
        [Call("transition", ("to", "b")), Call("set-field", ("name", "owner"), ("value", "x"))], null);

    private static Event Submit => new("submit", "p1", "dev", D(("trigger", "go")));

    private static ValidatorDefinition HasOwner(string value, Severity sev = Severity.Error, IReadOnlyList<string>? states = null) =>
        new("owner-mismatch", "owner must match", sev, Call("field-equals", ("name", "owner"), ("value", value)), states);

    private static async Task<Outcome<Plan>> Plan(IReadOnlyList<ValidatorDefinition> validators)
    {
        var registry = CommandRegistry.Build([new BuiltIns(), new Source()]).Value!;
        var store = new InMemoryStateStore();
        store.Seed(new ItemSnapshot("p1", "a", D(), 0));
        store.Seed(new ItemSnapshot("c1", "a", D(), 0));
        return await new Planner(store, registry, [Go], null, validators).Plan(Submit, Ct);
    }

    [Fact]
    public async Task No_validators_no_findings() => (await Plan([])).Value!.Findings.ShouldBeEmpty();

    [Fact]
    public async Task Passing_validator_sees_post_plan_state()
    {
        // owner is set only by the plan itself, so passing proves the post-plan snapshot is used.
        (await Plan([HasOwner("x")])).Value!.Findings.ShouldBeEmpty();
    }

    [Fact]
    public async Task False_result_is_finding_with_validator_code_message_and_severity()
    {
        var f = (await Plan([HasOwner("nope", Severity.Warning)])).Value!.Findings.ShouldHaveSingleItem();
        (f.Violation.Code, f.Violation.Message, f.Severity).ShouldBe(("owner-mismatch", "owner must match", Severity.Warning));
    }

    [Fact]
    public async Task States_filter_uses_post_state()
    {
        (await Plan([HasOwner("nope", states: ["a"])])).Value!.Findings.ShouldBeEmpty();
        (await Plan([HasOwner("nope", states: ["b"])])).Value!.Findings.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Command_violation_is_error_finding_with_that_violation()
    {
        var f = (await Plan([new ValidatorDefinition("v", "m", Severity.Warning, Call("test-fail"))])).Value!.Findings.ShouldHaveSingleItem();
        (f.Violation.Code, f.Severity).ShouldBe(("boom", Severity.Error));
    }

    [Fact]
    public async Task Writes_validator_is_error_validator_writes()
    {
        var f = (await Plan([new ValidatorDefinition("v", "m", Severity.Warning, Call("test-writer"))])).Value!.Findings.ShouldHaveSingleItem();
        (f.Violation.Code, f.Severity).ShouldBe(("validator-writes", Severity.Error));
    }

    [Fact]
    public async Task Unknown_command_is_error_finding()
    {
        var f = (await Plan([new ValidatorDefinition("v", "m", Severity.Warning, Call("nope"))])).Value!.Findings.ShouldHaveSingleItem();
        (f.Violation.Code, f.Severity).ShouldBe(("unknown-command", Severity.Error));
    }

    [Fact]
    public async Task Validator_reads_other_items_through_overlay_index()
    {
        // 2 seeded items + none created: count == 3 is false, proving Items is wired and sees the real set.
        var f = (await Plan([new ValidatorDefinition("v", "m", Severity.Error, Call("test-count-items"))])).Value!.Findings;
        f.ShouldBe([new Finding(new Violation("v", "m"), Severity.Error)]);
    }

    [Fact]
    public async Task Validators_do_not_change_the_steps()
    {
        var plain = (await Plan([])).Value!;
        var validated = (await Plan([HasOwner("x")])).Value!;
        validated.Steps.Select(x => x.ItemId).ShouldBe(plain.Steps.Select(x => x.ItemId));
        validated.Steps.SelectMany(x => x.Ops).ShouldBe(plain.Steps.SelectMany(x => x.Ops));
    }
}
