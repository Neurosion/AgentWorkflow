using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

// Neutral values (constraint trees, JSON Schemas) as YAML nodes, for lowered command inputs.
internal static class ConstraintYaml
{
    // Text stays text (not plain), so "10" is not read back as a number.
    public static YNode ToNode(object? value) => value switch
    {
        null => new YScalar("null", true),
        string s => new YScalar(s, false),
        bool b => new YScalar(b ? "true" : "false", true),
        long or int or double => new YScalar(Convert.ToString(value, CultureInfo.InvariantCulture)!, true),
        IReadOnlyDictionary<string, object?> m => new YMap(m.ToDictionary(p => p.Key, p => ToNode(p.Value), StringComparer.Ordinal)),
        System.Collections.IEnumerable e => new YSeq([.. e.Cast<object?>().Select(ToNode)]),
        _ => new YScalar(value.ToString() ?? "", false),
    };
}
