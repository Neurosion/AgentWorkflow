using System.Globalization;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Policy;

// Child ids are <parent>-<suffix><n>, numbered per suffix and never reused.
public static class ChildIds
{
    // Existing children win over a stale or missing counter, so hand-made and legacy children never collide.
    public static int Start(string suffix, int? counter, IEnumerable<WorkItemId> existing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(suffix);
        var highest = existing.Select(id => NumberOf(id, suffix)).OfType<int>().DefaultIfEmpty(0).Max();
        // Checked: a hand-made child numbered int.MaxValue must not wrap the start back below existing ids.
        return Math.Max(counter ?? 1, checked(highest + 1));
    }

    public static WorkItemId Format(WorkItemId parent, string suffix, int n) => new($"{parent}-{suffix}{n}");

    private static int? NumberOf(WorkItemId id, string suffix)
    {
        var last = id.Value[(id.Value.LastIndexOf('-') + 1)..];
        var digits = last.StartsWith(suffix, StringComparison.Ordinal) ? last[suffix.Length..] : "";
        return digits.Length > 0 && digits.All(char.IsAsciiDigit)
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                ? n
                : null;
    }
}
