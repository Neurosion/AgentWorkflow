using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

public sealed class SectionsPresentGuard(IReadOnlyList<SectionName> sections) : IGuard
{
    public const string GuardName = "sections-present";

    public string Name => GuardName;

    // Guards run before output is applied, so only stored sections count.
    public bool ReadsOutput => false;

    public IReadOnlyList<Violation> Check(GuardContext context) =>
        sections
            .Where(s => string.IsNullOrWhiteSpace(context.Item.Sections.GetValueOrDefault(s)))
            .Select(s => new Violation(ViolationCode.GuardFailed, $"Section '{s}' is missing or empty.", s.Value))
            .ToList();
}
