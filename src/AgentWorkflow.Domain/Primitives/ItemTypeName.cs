namespace AgentWorkflow.Domain.Primitives;

public sealed record ItemTypeName : NonBlankString
{
    public ItemTypeName(string value) : base(value) { }

    public static Outcome<ItemTypeName> Create(string? value) => Create(value, v => new ItemTypeName(v));
}
