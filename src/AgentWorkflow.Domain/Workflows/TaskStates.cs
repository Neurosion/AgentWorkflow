using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Ordered: "at or past" is by position, so task progress needs no per-status config.
public sealed class TaskStates
{
    public static TaskStates Empty { get; } = new([]);

    public TaskStates(IEnumerable<StateName> statuses)
    {
        var list = statuses.ToList();
        var violations = Validate(list);
        if (violations.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", violations.Select(v => v.Message)), nameof(statuses));
        }

        Statuses = list.AsReadOnly();
    }

    public IReadOnlyList<StateName> Statuses { get; }

    public static Outcome<TaskStates> Create(IEnumerable<StateName> statuses)
    {
        var list = statuses.ToList();
        var violations = Validate(list);
        return violations.Count == 0 ? Outcome.Ok(new TaskStates(list)) : Outcome.Fail<TaskStates>(violations);
    }

    public bool Contains(StateName status) => Statuses.Contains(status);

    // Unknown status or threshold never counts as reached: readiness fails closed.
    public bool IsAtOrPast(StateName status, StateName threshold)
    {
        var at = IndexOf(status);
        var min = IndexOf(threshold);
        return at >= 0 && min >= 0 && at >= min;
    }

    private int IndexOf(StateName status)
    {
        for (var i = 0; i < Statuses.Count; i++)
        {
            if (Statuses[i] == status)
            {
                return i;
            }
        }

        return -1;
    }

    private static List<Violation> Validate(List<StateName> statuses) =>
        statuses.GroupBy(s => s).Where(g => g.Count() > 1)
            .Select(g => new Violation(ViolationCode.Rejected, $"Task status '{g.Key}' is declared more than once.", g.Key.Value))
            .ToList();
}
