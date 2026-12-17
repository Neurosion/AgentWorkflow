using static AgentWorkflow.Core.Commands.OutputValues;

namespace AgentWorkflow.Core.Commands;

// Every criterion id lands in exactly one of met/unmet; unmet needs a non-blank reason; met must have none.
internal static class OutputReview
{
    // The review output fields. The one place their names are spelled.
    public const string Met = "met";
    public const string Unmet = "unmet";
    public const string UnmetReasons = "unmet-reasons";

    public static List<string> Problems(IReadOnlyList<string> criteria, IReadOnlyList<string> met, IReadOnlyList<string> unmet, object? reasons)
    {
        var problems = new List<string>();
        var known = criteria.ToHashSet();
        problems.AddRange(met.Concat(unmet).Where(id => !known.Contains(id)).Distinct().Select(id => $"unknown criterion '{id}'."));
        problems.AddRange(Duplicates(met).Select(id => $"criterion '{id}' listed twice in met."));
        problems.AddRange(Duplicates(unmet).Select(id => $"criterion '{id}' listed twice in unmet."));
        problems.AddRange(met.Intersect(unmet).Distinct().Select(id => $"criterion '{id}' is in both met and unmet."));
        problems.AddRange(criteria.Distinct().Where(id => !met.Contains(id) && !unmet.Contains(id)).Select(id => $"criterion '{id}' is neither met nor unmet."));
        problems.AddRange(unmet.Distinct().Where(id => known.Contains(id) && !met.Contains(id) && !HasReason(reasons, id)).Select(id => $"unmet criterion '{id}' has no reason."));
        problems.AddRange(met.Distinct().Where(id => !unmet.Contains(id) && HasReason(reasons, id)).Select(id => $"met criterion '{id}' has a reason."));
        return problems;
    }

    private static IEnumerable<string> Duplicates(IEnumerable<string> ids) =>
        ids.GroupBy(i => i).Where(g => g.Count() > 1).Select(g => g.Key);

    private static bool HasReason(object? reasons, string id) =>
        TryGet(reasons, id, out var v) && v is not null && !string.IsNullOrWhiteSpace(Text(v));
}
