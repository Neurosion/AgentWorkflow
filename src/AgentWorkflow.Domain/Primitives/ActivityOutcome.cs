namespace AgentWorkflow.Domain.Primitives;

public sealed record ActivityOutcome : KindValue
{
    public static readonly ActivityOutcome Clean = new("clean");
    public static readonly ActivityOutcome Findings = new("findings");

    public static IReadOnlyList<ActivityOutcome> WellKnown { get; } = [Clean, Findings];

    public ActivityOutcome(string value) : base(value) { }

    private protected override IEnumerable<KindValue> Known => WellKnown;

    public static Outcome<ActivityOutcome> Create(string? value) => Create(value, v => new ActivityOutcome(v));
}
