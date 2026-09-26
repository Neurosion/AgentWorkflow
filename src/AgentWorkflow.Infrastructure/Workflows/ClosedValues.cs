using System.Reflection;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Infrastructure.Workflows;

// Parses a closed Domain value object (StateKind, StateClass, ...) from its static instances, so no list is repeated here.
internal static class ClosedValues<T>
    where T : NonBlankString
{
    private static readonly Dictionary<string, T> All = typeof(T)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.FieldType == typeof(T))
        .Select(f => (T)f.GetValue(null)!)
        .ToDictionary(v => v.Value, StringComparer.Ordinal);

    // The schema enum admits only known values; a miss means schema and Domain drifted.
    public static T Parse(string value) =>
        All.TryGetValue(value, out var known)
            ? known
            : throw new InvalidOperationException($"'{value}' is not a {typeof(T).Name}; workflow.schema.json and the Domain disagree.");
}
