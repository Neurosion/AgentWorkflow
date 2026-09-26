namespace AgentWorkflow.Domain.Primitives;

public sealed record TriggerName : NonBlankString
{
    public TriggerName(string value) : base(value) { }

    public static Outcome<TriggerName> Create(string? value) => Create(value, v => new TriggerName(v));
}
