namespace AgentWorkflow.Application.Primitives;

public sealed record ActorId : NonBlankString
{
    public ActorId(string value) : base(value) { }

    public static Outcome<ActorId> Create(string? value) => Create(value, v => new ActorId(v));
}
