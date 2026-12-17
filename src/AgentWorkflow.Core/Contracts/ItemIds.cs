namespace AgentWorkflow.Core.Contracts;

// An item id is one safe path segment: stores that key files or notes by id rely on this check.
public static class ItemIds
{
    public const int MaxLength = 128;

    public static bool IsSafe(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxLength && !id.Contains("..", StringComparison.Ordinal)
        && id.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-');
}
