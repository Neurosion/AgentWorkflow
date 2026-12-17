using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class PossibilityGraphTests
{
    private static CommandCall Call(string name, string key, string value, CommandCall? @if = null) =>
        new(name, new Dictionary<string, object?> { [key] = value }, If: @if);

    private static ActionDefinition Act(string name, string from, string on, CommandCall[] doCalls, CommandCall? @if = null) =>
        new(name, from, new EventMatch(on), ["dev"], @if is { } g ? [g] : null, Do: doCalls);

    private static readonly CommandCall Guard = new("field-equals");

    [Fact]
    public void ChainIsAcyclicAndReachable()
    {
        var actions = new[]
        {
            Act("a", "todo", "submit", [Call("transition", "to", "doing")]),
            Act("b", "doing", "entered", [Call("emit", "event", "ping")]),
            Act("c", "doing", "ping", [Call("transition", "to", "done")]),
        };
        var graph = PossibilityGraph.Build(actions);

        graph.Analyze().ShouldBeEmpty();
        var reach = graph.Reachable("todo", "submit");
        reach.ShouldContain(new PossibilityNode("doing", "entered"));
        reach.ShouldContain(new PossibilityNode("doing", "ping"));
        reach.ShouldContain(new PossibilityNode("done", "moved"));
        reach.ShouldNotContain(new PossibilityNode("todo", "submit"));
    }

    [Fact]
    public void UnguardedEmitSelfLoopIsError()
    {
        var graph = PossibilityGraph.Build([Act("loop", "s", "go", [Call("emit", "event", "go")])]);

        var finding = graph.Analyze().ShouldHaveSingleItem();
        finding.Severity.ShouldBe(Severity.Error);
        finding.Violation.Code.ShouldBe("unguarded-cycle");
        finding.Violation.Message.ShouldContain("s/go");
    }

    [Fact]
    public void GuardedLoopIsWarning()
    {
        var actionGuard = PossibilityGraph.Build([Act("loop", "s", "go", [Call("emit", "event", "go")], Guard)]);
        var callGuard = PossibilityGraph.Build([Act("loop", "s", "go", [Call("emit", "event", "go", Guard)])]);

        foreach (var graph in new[] { actionGuard, callGuard })
        {
            var finding = graph.Analyze().ShouldHaveSingleItem();
            finding.Severity.ShouldBe(Severity.Warning);
            finding.Violation.Code.ShouldBe("guarded-cycle");
        }
    }

    [Fact]
    public void MixedCycleWithOneGuardIsWarning()
    {
        var graph = PossibilityGraph.Build(
        [
            Act("a", "s", "ping", [Call("emit", "event", "pong")]),
            Act("b", "s", "pong", [Call("emit", "event", "ping")], Guard),
        ]);

        var finding = graph.Analyze().ShouldHaveSingleItem();
        finding.Violation.Code.ShouldBe("guarded-cycle");
        finding.Violation.Message.ShouldContain("[a]");
        finding.Violation.Message.ShouldContain("[b]");
    }

    [Fact]
    public void WildcardEmitNameLoops()
    {
        var graph = PossibilityGraph.Build(
        [
            Act("relay", "s", "go", [Call("emit", "event", "$next")]),
        ]);

        var finding = graph.Analyze().ShouldHaveSingleItem();
        finding.Violation.Code.ShouldBe("unguarded-cycle");
    }

    [Fact]
    public void WildcardTransitionReachesEveryMovedNode()
    {
        var graph = PossibilityGraph.Build(
        [
            Act("jump", "a", "submit", [Call("transition", "to", "$dest")]),
            Act("watch", "b", "entered", []),
        ]);

        graph.Reachable("a", "submit").ShouldContain(new PossibilityNode("b", "entered"));
    }

    [Fact]
    public void EmitToLiteralTargetsAnyStateWithMatchingAction()
    {
        var graph = PossibilityGraph.Build(
        [
            Act("kick", "a", "go", [new CommandCall("emit-to", new Dictionary<string, object?> { ["item"] = "x", ["event"] = "wake" })]),
            Act("wake", "z", "wake", [Call("emit", "event", "go")]),
            Act("kick2", "z", "go", []),
        ]);
        graph.Reachable("a", "go").ShouldContain(new PossibilityNode("z", "wake"));

        graph.Analyze().ShouldBeEmpty();
    }

    [Fact]
    public void EmitToCanCloseCycleAcrossItems()
    {
        var graph = PossibilityGraph.Build(
        [
            Act("a", "s", "go", [new CommandCall("emit-to", new Dictionary<string, object?> { ["item"] = "x", ["event"] = "go" })]),
        ]);

        graph.Analyze().ShouldHaveSingleItem().Violation.Code.ShouldBe("unguarded-cycle");
    }

    [Fact]
    public void LoweredStateMachineCycleReportedOnce()
    {
        var machine = new StateMachine("a", ["a", "b"],
        [
            new StateMove("go", "a", "b", ["dev"]),
            new StateMove("back", "b", "a", ["dev"]),
        ]);
        var lowered = StateMachineLowering.Lower(machine);
        // Lowered actions react to `submit`; add reactions on `entered` so the moves chain.
        var chain = lowered.Concat(
        [
            Act("auto-back", "b", "entered", [Call("transition", "to", "a")]),
            Act("auto-go", "a", "entered", [Call("transition", "to", "b")]),
        ]).ToList();

        PossibilityGraph.Build(lowered).Analyze().ShouldBeEmpty();
        var findings = PossibilityGraph.Build(chain).Analyze();
        findings.ShouldHaveSingleItem().Violation.Code.ShouldBe("unguarded-cycle");
    }

    [Fact]
    public void AcyclicWorkflowHasNoFindings()
    {
        var machine = new StateMachine("a", ["a", "b", "c"],
        [
            new StateMove("go", "a", "b", ["dev"]),
            new StateMove("go", "b", "c", ["dev"]),
        ]);

        PossibilityGraph.Build(StateMachineLowering.Lower(machine)).Analyze().ShouldBeEmpty();
    }

    [Fact]
    public void MovedHandlerWithoutTransitionIsSelfLoop()
    {
        var graph = PossibilityGraph.Build([Act("h", "s", "moved", [Call("set-field", "name", "x")])]);

        var finding = graph.Analyze().ShouldHaveSingleItem();
        finding.Violation.Code.ShouldBe("unguarded-cycle");
        finding.Severity.ShouldBe(Severity.Error);
    }

    [Fact]
    public void TransitionToSameStateStillEmitsMovedButNotEntered()
    {
        var graph = PossibilityGraph.Build(
        [
            Act("stay", "s", "go", [Call("transition", "to", "s")]),
            Act("m", "s", "moved", []),
            Act("e", "s", "entered", []),
        ]);

        var reach = graph.Reachable("s", "go");
        reach.ShouldContain(new PossibilityNode("s", "moved"));
        reach.ShouldNotContain(new PossibilityNode("s", "entered"));
    }

    [Fact]
    public void EmitInBeforeCreatesEdgeButAfterDoesNot()
    {
        var emitPing = Call("emit", "event", "ping");
        var inBefore = PossibilityGraph.Build([new ActionDefinition("a", "s", new EventMatch("go"), ["dev"], Before: [emitPing])]);
        var inAfter = PossibilityGraph.Build([new ActionDefinition("a", "s", new EventMatch("go"), ["dev"], After: [emitPing])]);

        inBefore.Reachable("s", "go").ShouldContain(new PossibilityNode("s", "ping"));
        inAfter.Reachable("s", "go").ShouldNotContain(new PossibilityNode("s", "ping"));
    }
}
