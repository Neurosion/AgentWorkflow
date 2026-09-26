namespace AgentWorkflow.Domain.Persistence;

public interface ISpecification<in T>
{
    // What a provider must support to evaluate this node; drives ProviderCapabilities.Check.
    IEnumerable<QueryTerm> Terms { get; }

    bool IsSatisfiedBy(T candidate);
}
