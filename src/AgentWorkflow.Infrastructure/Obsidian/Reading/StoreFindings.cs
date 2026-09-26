using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Accumulates read annotations for one item; becomes its StoreReport.
public sealed class StoreFindings
{
    private readonly List<Violation> _blocking = [];
    private readonly List<Violation> _warnings = [];

    public StoreFindings Block(ViolationCode code, string message, string? target)
    {
        _blocking.Add(new(code, message, target));
        return this;
    }

    public StoreFindings Warn(ViolationCode code, string message, string? target)
    {
        _warnings.Add(new(code, message, target));
        return this;
    }

    public StoreReport ToReport() => _blocking.Count + _warnings.Count == 0 ? StoreReport.Empty : new(_blocking.Distinct(), _warnings.Distinct());
}
