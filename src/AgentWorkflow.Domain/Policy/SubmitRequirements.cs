using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

public sealed record SubmitRequirements(SchemaRef? Schema, IReadOnlyList<string> Fields, OutputMatch? When, IReadOnlyList<string> Keys);
