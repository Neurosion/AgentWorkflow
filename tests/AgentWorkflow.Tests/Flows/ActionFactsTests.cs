using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Contracts;
using Shouldly;

namespace AgentWorkflow.Tests.Flows;

// The reads of an action's trigger, target state and claim that the engine reports, the diagram and the export share.
public sealed class ActionFactsTests
{
    private static ActionDefinition Action(EventMatch on, params CommandCall[] steps) =>
        new("a", "todo", on, ["agent"], Do: steps.Length == 0 ? null : steps);

    private static CommandCall Transition(string to) => new("transition", new Dictionary<string, object?> { ["to"] = to });

    private static CommandCall Take(string duration) => new("lease-take", new Dictionary<string, object?> { ["duration"] = duration });

    [Fact]
    public void Trigger_is_the_data_trigger_or_else_the_event_name()
    {
        var explicitTrigger = Action(new EventMatch("submit", new Dictionary<string, object?> { ["trigger"] = "finish" }));
        var eventMove = Action(new EventMatch("lease-expired"));

        var result = new[] { ActionFacts.Trigger(explicitTrigger), ActionFacts.Trigger(eventMove) };

        result.ShouldBe(["finish", "lease-expired"]);
    }

    [Fact]
    public void Target_is_the_first_transition_call_or_null()
    {
        var none = Action(new EventMatch("submit"));
        var one = Action(new EventMatch("submit"), Transition("x"));
        var two = Action(new EventMatch("submit"), Transition("x"), Transition("y"));

        var result = new[] { ActionFacts.Target(none), ActionFacts.Target(one), ActionFacts.Target(two) };

        result.ShouldBe([null, "x", "x"]);
    }

    [Fact]
    public void Claims_and_lease_duration_read_the_lease_take_step()
    {
        var claiming = Action(new EventMatch("claim"), Take("PT2H"), Transition("doing"));
        var plain = Action(new EventMatch("submit"), Transition("done"));

        var result = (ActionFacts.Claims(claiming), ActionFacts.LeaseDuration(claiming), ActionFacts.Claims(plain), ActionFacts.LeaseDuration(plain));

        result.ShouldBe((true, "PT2H", false, (string?)null));
    }
}
