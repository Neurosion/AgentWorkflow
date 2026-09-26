namespace AgentWorkflow.Domain.Primitives;

public sealed record RelationKind : KindValue
{
    public static readonly RelationKind DependsOn = new("depends-on");
    public static readonly RelationKind Blocks = new("blocks");
    public static readonly RelationKind References = new("references");
    public static readonly RelationKind Parent = new("parent");
    public static readonly RelationKind Child = new("child");

    public static IReadOnlyList<RelationKind> WellKnown { get; } = [DependsOn, Blocks, References, Parent, Child];

    public RelationKind(string value) : base(value) { }

    public bool IsHierarchy => this == Parent || this == Child;

    private protected override IEnumerable<KindValue> Known => WellKnown;

    public static Outcome<RelationKind> Create(string? value) => Create(value, v => new RelationKind(v));
}
