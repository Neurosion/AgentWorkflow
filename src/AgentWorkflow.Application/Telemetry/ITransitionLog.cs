namespace AgentWorkflow.Application.Telemetry;

// One state change applied by a submit, a parent advance or a lease expiry. Metadata only: never the output or any content.
// Operation groups the steps of one operation. EnteredFrom is when the item entered From (its previous transition), Started
// its first transition; both null when the item has no earlier transition. Rework: the item re-entered a state it already entered.
public sealed record TransitionEvent(
    DateTimeOffset At,
    string Operation,
    string Item,
    string Trigger,
    string From,
    string To,
    string Role,
    string Actor,
    string Workflow = "",
    string Type = "",
    string Source = TransitionSources.Submit,
    DateTimeOffset? EnteredFrom = null,
    DateTimeOffset? Started = null,
    bool Rework = false,
    bool Terminal = false);

public static class TransitionSources
{
    public const string Submit = "submit";
    public const string Advance = "advance";
    public const string Expiry = "expiry";
}

public interface ITransitionLog
{
    void Record(TransitionEvent transition);
}

public sealed class NullTransitionLog : ITransitionLog
{
    public static readonly NullTransitionLog Instance = new();

    public void Record(TransitionEvent transition)
    {
    }
}
