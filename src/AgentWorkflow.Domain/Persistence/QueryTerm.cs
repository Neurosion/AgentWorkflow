namespace AgentWorkflow.Domain.Persistence;

public sealed record QueryTerm(string Field, QueryFeature Feature)
{
    public string Field { get; } = !string.IsNullOrWhiteSpace(Field) ? Field : throw new ArgumentException("Field must not be blank.", nameof(Field));

    public QueryFeature Feature { get; } = Feature ?? throw new ArgumentNullException(nameof(Feature));
}
