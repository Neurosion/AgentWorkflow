namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

internal static class Nullables
{
    // All-or-nothing: one unreadable element makes the whole value unreadable.
    public static List<T>? AllOrNull<T>(this IEnumerable<T?> items)
        where T : class
    {
        var list = new List<T>();
        foreach (var item in items)
        {
            if (item is null)
            {
                return null;
            }

            list.Add(item);
        }

        return list;
    }
}
