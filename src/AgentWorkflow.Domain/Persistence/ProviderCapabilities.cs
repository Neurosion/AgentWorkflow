using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Persistence;

// Declared as (target, feature) pairs: a feature supported on one target says nothing about another.
public sealed class ProviderCapabilities(IEnumerable<QueryTerm> supported)
{
    private readonly HashSet<QueryTerm> _supported = Validate(supported);

    public IReadOnlySet<QueryTerm> Supported => _supported;

    private static HashSet<QueryTerm> Validate(IEnumerable<QueryTerm> supported)
    {
        HashSet<QueryTerm> terms = [.. supported ?? throw new ArgumentNullException(nameof(supported))];
        return terms.FirstOrDefault(t => t.IsHierarchyRelation) is { } hierarchy
            ? throw new ArgumentException($"'{hierarchy.Target}' can't be supported: the hierarchy is queried by the parent field.", nameof(supported))
            : terms;
    }

    // One violation per unsupported target, so the caller sees every reason at once.
    public IReadOnlyList<Violation> Check<T>(ISpecification<T> spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return
        [
            .. spec.Terms
                .Where(t => !_supported.Contains(t))
                .GroupBy(t => t.Target)
                .Select(g => new Violation(
                    ViolationCode.NotSupported,
                    $"Query on '{g.Key}' ({string.Join(", ", g.Select(t => t.Feature.Value).Distinct())}) is not supported by this store.",
                    g.Key)),
        ];
    }
}
