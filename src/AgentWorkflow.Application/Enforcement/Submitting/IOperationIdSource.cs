using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Enforcement.Submitting;

// Ties one submit's writes (children, targets, records) together; tests inject a deterministic source.
public interface IOperationIdSource
{
    OperationId Next();
}

public sealed class GuidOperationIds : IOperationIdSource
{
    public OperationId Next() => new(Guid.NewGuid().ToString("N"));
}
