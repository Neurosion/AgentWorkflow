using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;

namespace AgentWorkflow.Tests.Deploy;

// The shipped dashboard JSON and the panel expressions the promtool fixtures run.
internal static partial class DashboardFile
{
    public static string Path { get; } = System.IO.Path.Combine(SourceTree.Root, "deploy", "grafana", "dashboards", "agentworkflow.json");

    public static string FixtureDir { get; } = System.IO.Path.Combine(SourceTree.Root, "deploy", "grafana", "tests", "dashboard");

    public static readonly string[] Variables = ["workspace", "workflow", "role", "model", "source", "item"];

    public static readonly string[] Weights = ["w_input", "w_output", "w_cacheRead", "w_cacheCreation"];

    public static JsonDocument Load() => JsonDocument.Parse(File.ReadAllText(Path));

    public static IReadOnlyList<JsonElement> Panels(JsonDocument doc) =>
        doc.RootElement.GetProperty("panels").EnumerateArray().ToList();

    public static IReadOnlyList<JsonElement> NonRowPanels(JsonDocument doc) =>
        Panels(doc).Where(p => p.GetProperty("type").GetString() != "row").ToList();

    public static string Title(JsonElement panel) => panel.GetProperty("title").GetString()!;

    public static IReadOnlyList<string> Exprs(JsonElement panel) =>
        panel.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("expr").GetString()!).ToList();

    // Grafana's own interpolation, reduced to what the dashboard uses.
    public static string Interpolate(string expr, string range, string interval, IReadOnlyDictionary<string, string> overrides)
    {
        var result = expr.Replace("$__range", range).Replace("$__interval", interval)
            .Replace("${groupby:csv}", overrides.TryGetValue("groupby", out var groupBy) ? groupBy : "model");
        foreach (var name in Variables)
        {
            result = result.Replace("$" + name, overrides.TryGetValue(name, out var value) ? value : ".*");
        }

        foreach (var name in Weights)
        {
            result = result.Replace("$" + name, overrides.TryGetValue(name, out var value) ? value : "1");
        }

        return result;
    }

    public static string PanelExpr(JsonDocument doc, string title, int target, string range, string interval, IReadOnlyDictionary<string, string> overrides)
    {
        var panel = NonRowPanels(doc).Single(p => Title(p) == title);
        return Interpolate(Exprs(panel)[target], range, interval, overrides);
    }

    // The (metric, label) each template variable lists with label_values.
    public static IEnumerable<(string Metric, string Label)> VariableQueries(JsonDocument doc) =>
        doc.RootElement.GetProperty("templating").GetProperty("list").EnumerateArray()
            .Where(v => v.TryGetProperty("definition", out _))
            .Select(v => LabelValuesPattern().Match(v.GetProperty("definition").GetString()!))
            .Select(m => (m.Groups[1].Value, m.Groups[2].Value));

    // Every metric an expression reads, with or without matchers: what is left once strings, matchers and label lists are gone.
    public static IEnumerable<string> Metrics(string expr)
    {
        var bare = LabelListPattern().Replace(MatchersPattern().Replace(StringPattern().Replace(expr, ""), ""), " ");
        return MetricPattern().Matches(bare).Select(m => m.Value).Distinct();
    }

    // Labels named in by, on and group clauses.
    public static IEnumerable<string> GroupingLabels(string expr) =>
        LabelListPattern().Matches(StringPattern().Replace(expr, ""))
            .SelectMany(m => m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct();

    public static IEnumerable<string> MatcherLabels(string matchers) =>
        MatcherPattern().Matches(matchers).Select(m => m.Groups[1].Value);

    // metric{matchers} selectors of aw and Claude series.
    public static IEnumerable<(string Metric, string Matchers)> Selectors(string expr) =>
        SelectorPattern().Matches(expr).Select(m => (m.Groups[1].Value, m.Groups[2].Value));

    [GeneratedRegex(@"\b((?:aw|claude_code)_[A-Za-z_]+)\{([^}]*)\}")]
    private static partial Regex SelectorPattern();

    [GeneratedRegex(@"^label_values\((\w+), (\w+)\)$")]
    private static partial Regex LabelValuesPattern();

    [GeneratedRegex("\"[^\"]*\"")]
    private static partial Regex StringPattern();

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex MatchersPattern();

    [GeneratedRegex(@"\b(?:by|on|without|ignoring|group_left|group_right)\s*\(([^)]*)\)")]
    private static partial Regex LabelListPattern();

    [GeneratedRegex(@"\b(?:aw|claude_code)_\w+")]
    private static partial Regex MetricPattern();

    [GeneratedRegex(@"(\w+)\s*(?:=~|!~|!=|=)")]
    private static partial Regex MatcherPattern();
}
