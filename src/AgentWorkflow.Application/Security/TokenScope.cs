namespace AgentWorkflow.Application.Security;

// What a run grant may do: the roles it may hand out and, when Items is set, the only items they may act on. Items null = any.
public sealed record TokenScope(string WorkflowId, IReadOnlySet<string> Roles, IReadOnlySet<string>? Items, DateTimeOffset Expires);
