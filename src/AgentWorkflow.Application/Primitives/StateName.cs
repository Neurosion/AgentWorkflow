namespace AgentWorkflow.Application.Primitives;

public sealed record StateName : NonBlankString
{
    public StateName(string value) : base(value) { }

    public static Outcome<StateName> Create(string? value) => Create(value, v => new StateName(v));
}
