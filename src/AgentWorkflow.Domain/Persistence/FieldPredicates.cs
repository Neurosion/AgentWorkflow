namespace AgentWorkflow.Domain.Persistence;

// Multi-valued fields match when any value matches.
public sealed class FieldEquals<T>(Field<T> field, string value) : ISpecification<T>
{
    public Field<T> Field { get; } = field ?? throw new ArgumentNullException(nameof(field));

    public string Value { get; } = value ?? throw new ArgumentNullException(nameof(value));

    public IEnumerable<QueryTerm> Terms => [QueryTerm.OnField(Field.Name, QueryFeature.Equality)];

    public bool IsSatisfiedBy(T candidate) => Field.Read(candidate).Contains(Value, StringComparer.Ordinal);
}

public sealed class FieldIn<T>(Field<T> field, IEnumerable<string> values) : ISpecification<T>
{
    public Field<T> Field { get; } = field ?? throw new ArgumentNullException(nameof(field));

    public IReadOnlyList<string> Values { get; } = [.. values ?? throw new ArgumentNullException(nameof(values))];

    public IEnumerable<QueryTerm> Terms => [QueryTerm.OnField(Field.Name, QueryFeature.Membership)];

    public bool IsSatisfiedBy(T candidate) => Field.Read(candidate).Intersect(Values, StringComparer.Ordinal).Any();
}
