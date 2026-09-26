namespace AgentWorkflow.Domain.Persistence;

public sealed class And<T>(params IEnumerable<ISpecification<T>> children) : ISpecification<T>
{
    public IReadOnlyList<ISpecification<T>> Children { get; } = [.. children];

    public IEnumerable<QueryTerm> Terms => Children.SelectMany(c => c.Terms);

    public bool IsSatisfiedBy(T candidate) => Children.All(c => c.IsSatisfiedBy(candidate));
}

public sealed class Or<T>(params IEnumerable<ISpecification<T>> children) : ISpecification<T>
{
    public IReadOnlyList<ISpecification<T>> Children { get; } = [.. children];

    public IEnumerable<QueryTerm> Terms => Children.SelectMany(c => c.Terms);

    public bool IsSatisfiedBy(T candidate) => Children.Any(c => c.IsSatisfiedBy(candidate));
}

public sealed class Not<T>(ISpecification<T> child) : ISpecification<T>
{
    public ISpecification<T> Child { get; } = child ?? throw new ArgumentNullException(nameof(child));

    public IEnumerable<QueryTerm> Terms => Child.Terms;

    public bool IsSatisfiedBy(T candidate) => !Child.IsSatisfiedBy(candidate);
}
