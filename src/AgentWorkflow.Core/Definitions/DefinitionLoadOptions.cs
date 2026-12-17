using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

/// <summary>What a definition load is judged against: the running version, the renamed and removed names, and the rules added over time. Tests inject their own.</summary>
public sealed record DefinitionLoadOptions(PackageVersion Running, DefinitionHistory History, IReadOnlyList<IDefinitionRule> Rules)
{
    /// <summary>The running package's version, the shipped history and the shipped rules.</summary>
    public static DefinitionLoadOptions Shipped { get; } = new(PackageVersion.Running, DefinitionHistory.Shipped, DefinitionRules.Shipped);
}
