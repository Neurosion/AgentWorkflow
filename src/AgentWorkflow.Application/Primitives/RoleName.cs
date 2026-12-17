namespace AgentWorkflow.Application.Primitives;

public sealed record RoleName : NonBlankString
{
    public RoleName(string value) : base(value) { }

    public static Outcome<RoleName> Create(string? value) => Create(value, v => new RoleName(v));
}
