namespace AgentWorkflow.Domain.Primitives;

public sealed record ActivityRef : NonBlankString
{
    public ActivityRef(string value) : base(value) { }

    public static Outcome<ActivityRef> Create(string? value) => Create(value, v => new ActivityRef(v));
}
