namespace AgentWorkflow.Domain.WorkItems;

internal static class Require
{
    public static string NonBlank(string value, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    public static string? NullOrNonBlank(string? value, string name) =>
        value is null ? null : NonBlank(value, name);
}
