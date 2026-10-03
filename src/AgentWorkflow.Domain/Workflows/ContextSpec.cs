using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// What a claimed item shows its holder: its own sections plus the listed parent sections.
public sealed record ContextSpec(IReadOnlyList<SectionName> Sections, IReadOnlyList<SectionName> Parent);
