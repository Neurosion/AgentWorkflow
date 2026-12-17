using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class DefinitionTests
{
    private sealed class TestRegistry(params (string Name, Effect Effect, bool SideEffects)[] specs) : ICommandRegistry
    {
        public Outcome<CommandSpec> Find(string name) =>
            specs.Where(s => s.Name == name).Select(s => new CommandSpec(s.Name, s.Effect, null,
                (_, _) => Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null))), SideEffects: s.SideEffects)).FirstOrDefault() is { } spec
                ? new Outcome<CommandSpec>.Ok(spec)
                : Outcome<CommandSpec>.Fail("unknown-command", name);

        public Task<Outcome<CommandResult>> Invoke(string name, CommandContext context, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static readonly TestRegistry Registry = new(("read", Effect.Reads, false), ("write", Effect.Writes, false), ("effect", Effect.Reads, true));

    private static ActionDefinition Action(
        CommandCall? @if = null,
        CommandCall[]? before = null,
        CommandCall[]? doCalls = null,
        CommandCall[]? after = null) =>
        new("a", "s", new EventMatch("submit"), ["dev"], @if is { } g ? [g] : null, before, doCalls, after);

    [Fact]
    public void ValidActionPasses() =>
        ActionChecker.Check(
            Action(new CommandCall("read"), [new CommandCall("read")], [new CommandCall("write")], [new CommandCall("read")]),
            Registry).ShouldBeNull();

    [Fact]
    public void UnknownCommandInDo() =>
        ActionChecker.Check(Action(doCalls: [new CommandCall("nope")]), Registry)!.Code.ShouldBe("unknown-command");

    [Fact]
    public void UnknownCommandInActionIf() =>
        ActionChecker.Check(Action(@if: new CommandCall("nope")), Registry)!.Code.ShouldBe("unknown-command");

    [Fact]
    public void ActionIfMustBeReads() =>
        ActionChecker.Check(Action(@if: new CommandCall("write")), Registry)!.Code.ShouldBe("if-not-reads");

    [Fact]
    public void PerCallIfMustBeReads() =>
        ActionChecker.Check(Action(doCalls: [new CommandCall("write", If: new CommandCall("write"))]), Registry)!
            .Code.ShouldBe("if-not-reads");

    // A catalog command without `read-only: true` is Effect.Reads with SideEffects: the Effect check alone lets it through.
    [Fact]
    public void ActionIfNamingASideEffectingCommandIsRefused()
    {
        var v = ActionChecker.Check(Action(@if: new CommandCall("effect")), Registry).ShouldNotBeNull();
        v.Code.ShouldBe("if-side-effects");
        v.Message.ShouldContain("'a'");
        v.Message.ShouldContain("'effect'");
    }

    [Theory]
    [InlineData("before")]
    [InlineData("do")]
    [InlineData("after")]
    public void PerCallIfNamingASideEffectingCommandIsRefused(string phase)
    {
        CommandCall[] calls = [new CommandCall("read", If: new CommandCall("effect"))];
        var action = phase switch { "before" => Action(before: calls), "do" => Action(doCalls: calls), _ => Action(after: calls) };
        ActionChecker.Check(action, Registry)!.Code.ShouldBe("if-side-effects");
    }

    [Fact]
    public void ASideEffectingCommandIsStillAllowedAsAStep() =>
        ActionChecker.Check(Action(before: [new CommandCall("effect")], doCalls: [new CommandCall("effect")], after: [new CommandCall("effect")]), Registry).ShouldBeNull();

    [Fact]
    public void WritesInBeforeRejected() =>
        ActionChecker.Check(Action(before: [new CommandCall("write")]), Registry)!.Code.ShouldBe("writes-outside-do");

    [Fact]
    public void WritesInAfterRejected() =>
        ActionChecker.Check(Action(after: [new CommandCall("write")]), Registry)!.Code.ShouldBe("writes-outside-do");

    [Fact]
    public void ReturnsFirstViolation() =>
        ActionChecker.Check(Action(before: [new CommandCall("write")], after: [new CommandCall("nope")]), Registry)!
            .Code.ShouldBe("writes-outside-do");

    [Fact]
    public void LowersOneActionPerMoveInOrder()
    {
        var machine = new StateMachine("a", ["a", "b", "c"],
        [
            new StateMove("go", "a", "b", ["dev", "system"]),
            new StateMove("next", "b", "c", ["qa"]),
        ]);

        var actions = StateMachineLowering.Lower(machine);

        actions.Count.ShouldBe(2);
        actions[0].From.ShouldBe("a");
        actions[0].On.Name.ShouldBe("submit");
        actions[0].On.Data!["trigger"].ShouldBe("go");
        actions[0].Roles.ShouldBe(["dev", "system"]);
        actions[0].Do!.Single().Name.ShouldBe("transition");
        actions[0].Do!.Single().Inputs!["to"].ShouldBe("b");
        actions[1].From.ShouldBe("b");
        actions[1].Do!.Single().Inputs!["to"].ShouldBe("c");
        actions[0].Name.ShouldNotBe(actions[1].Name);
    }

    [Fact]
    public void LoweringIsDeterministic()
    {
        var machine = new StateMachine("a", ["a", "b"], [new StateMove("go", "a", "b", ["dev"])]);
        StateMachineLowering.Lower(machine).Select(a => a.Name)
            .ShouldBe(StateMachineLowering.Lower(machine).Select(a => a.Name));
    }

    [Fact]
    public void LoweredActionsPassChecker()
    {
        var reg = new TestRegistry(("transition", Effect.Writes, false));
        var machine = new StateMachine("a", ["a", "b"], [new StateMove("go", "a", "b", ["dev"])]);
        StateMachineLowering.Lower(machine).ShouldAllBe(a => ActionChecker.Check(a, reg) == null);
    }
}
