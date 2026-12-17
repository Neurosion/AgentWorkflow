namespace AgentWorkflow.Application.Primitives;

public sealed record SectionName : NonBlankString
{
    public SectionName(string value) : base(value) { }

    public static Outcome<SectionName> Create(string? value) => Create(value, v => new SectionName(v));
}
