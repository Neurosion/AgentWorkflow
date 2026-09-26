namespace AgentWorkflow.Domain.Workflows;

// A transition's `when`: output field equals value.
public sealed record OutputMatch
{
    public OutputMatch(string field, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentNullException.ThrowIfNull(value);
        Field = field;
        Value = value;
    }

    public string Field { get; }

    public string Value { get; }
}
