using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

/// <summary>A check a newer package adds to what a workflow definition must satisfy, run over the compiled definition.</summary>
public interface IDefinitionRule
{
    /// <summary>The rule's identity: id, wire code, the version that added it and how to satisfy it.</summary>
    DefinitionRules.AddedRule Rule { get; }

    /// <summary>The places where <paramref name="definition"/> breaks the rule, each with a path and a detail; empty when it holds.</summary>
    IEnumerable<(string Path, string Detail)> Check(CombinedDefinition definition);
}

/// <summary>New definition rules go through here, so every refusal names the rule, the version that added it and the fix.</summary>
public static class DefinitionRules
{
    /// <summary>A rule's identity. <paramref name="Id"/> is stable and kebab-case; <paramref name="Fix"/> says what the author changes.</summary>
    public sealed record AddedRule(string Id, string Code, PackageVersion AddedIn, string Fix);

    /// <summary>The rules the shipped loader runs. Empty until a rule is added.</summary>
    public static IReadOnlyList<IDefinitionRule> Shipped { get; } = [];

    /// <summary>The refusal for <paramref name="rule"/> at <paramref name="path"/>, thrown inside the loader.</summary>
    public static Exception Refuse(AddedRule rule, string path, string detail)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var refusal = YamlLoadException.At(rule.Code, path, Message(rule, detail));
        return refusal;
    }

    /// <summary>The same refusal as a <see cref="Violation"/>, for a rule raised outside the loader's parse.</summary>
    public static Violation Violation(AddedRule rule, string? target, string detail)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var path = string.IsNullOrEmpty(target) ? "$" : target;
        var violation = new Violation(rule.Code, $"{path}: {Message(rule, detail)}", target);
        return violation;
    }

    private static string Message(AddedRule rule, string detail) =>
        $"{detail} (rule '{rule.Id}', added in {rule.AddedIn}). Fix: {rule.Fix}";
}
