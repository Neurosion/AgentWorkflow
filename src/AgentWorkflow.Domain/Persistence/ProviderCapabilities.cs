using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Persistence;

public sealed class ProviderCapabilities
{
    private readonly HashSet<string> _fields;
    private readonly HashSet<QueryFeature> _features;

    public ProviderCapabilities(IEnumerable<string> fields, IEnumerable<QueryFeature> features)
    {
        _fields = [.. fields ?? throw new ArgumentNullException(nameof(fields))];
        _features = [.. features ?? throw new ArgumentNullException(nameof(features))];
    }

    public IReadOnlySet<string> Fields => _fields;

    public IReadOnlySet<QueryFeature> Features => _features;

    // One violation per unsupported field, so the caller sees every reason at once.
    public IReadOnlyList<Violation> Check<T>(ISpecification<T> spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return
        [
            .. spec.Terms
                .Where(t => !_fields.Contains(t.Field) || !_features.Contains(t.Feature))
                .GroupBy(t => t.Field)
                .Select(g => new Violation(
                    ViolationCode.NotSupported,
                    $"Query on '{g.Key}' ({string.Join(", ", g.Select(t => t.Feature.Value).Distinct())}) is not supported by this store.",
                    g.Key)),
        ];
    }
}
