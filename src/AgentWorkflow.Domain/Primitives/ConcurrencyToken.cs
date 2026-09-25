namespace AgentWorkflow.Domain.Primitives;

public sealed record ConcurrencyToken : NonBlankString
{
    public ConcurrencyToken(string value) : base(value) { }

    public static Outcome<ConcurrencyToken> Create(string? value) => Create(value, v => new ConcurrencyToken(v));
}
