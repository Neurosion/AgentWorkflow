namespace AgentWorkflow.Domain.Primitives;

public sealed record ActivityKind : KindValue
{
    public static readonly ActivityKind ReviewPass = new("review-pass");
    public static readonly ActivityKind TestRun = new("test-run");
    public static readonly ActivityKind Merge = new("merge");
    public static readonly ActivityKind Build = new("build");

    public static IReadOnlyList<ActivityKind> WellKnown { get; } = [ReviewPass, TestRun, Merge, Build];

    public ActivityKind(string value) : base(value) { }

    private protected override IEnumerable<KindValue> Known => WellKnown;

    public static Outcome<ActivityKind> Create(string? value) => Create(value, v => new ActivityKind(v));
}
