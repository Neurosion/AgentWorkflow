namespace AgentWorkflow.Application.Telemetry;

// The OTEL_RESOURCE_ATTRIBUTES value for an agent a launch starts: what the environment already carries (such as the workspace),
// with this launch's own role, item, item type, state and actor replacing any earlier values. Values are escaped because the
// variable is comma- and '='-delimited.
public static class LaunchAttributes
{
    public const string Variable = "OTEL_RESOURCE_ATTRIBUTES";

    public static string Compose(string? inherited, string role, string item, string type, string state, string actor)
    {
        var own = new (string Key, string Value)[]
        {
            (TelemetryNames.Attributes.Role, role),
            (TelemetryNames.Attributes.Item, item),
            (TelemetryNames.Attributes.Type, type),
            (TelemetryNames.Attributes.State, state),
            (TelemetryNames.Attributes.Actor, actor),
        };
        var kept = (inherited ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(a => !own.Any(o => a.StartsWith(o.Key + "=", StringComparison.Ordinal)));
        return string.Join(',', kept.Concat(own.Where(o => !string.IsNullOrEmpty(o.Value)).Select(o => $"{o.Key}={Uri.EscapeDataString(o.Value)}")));
    }
}
