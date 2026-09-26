using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Open so a definition can name any field and get a load error; only Settable ones have a WorkItem command.
// ReadOnly ones are readable in expressions (item projections) but never set.
public sealed record ItemField : NonBlankString
{
    public static readonly ItemField Status = new("status");
    public static readonly ItemField Assignee = new("assignee");
    public static readonly ItemField Priority = new("priority");
    public static readonly ItemField Id = new("id");
    public static readonly ItemField Type = new("type");
    public static readonly ItemField Parent = new("parent");

    public static IReadOnlyList<ItemField> Settable { get; } = [Status, Assignee, Priority];

    public static IReadOnlyList<ItemField> ReadOnly { get; } = [Id, Type, Parent];

    public ItemField(string value) : base(value) { }

    public bool IsSettable => Settable.Contains(this);
}
