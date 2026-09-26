using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

public static class NotePaths
{
    private const string Extension = ".md";

    // Only notes directly in NotesFolder are items; subfolders (incl. TempFolder) never are.
    public static WorkItemId? IdOf(string? vaultPath, string notesFolder)
    {
        if (vaultPath is null)
        {
            return null;
        }

        var prefix = Folder(notesFolder) is { Length: > 0 } folder ? folder + "/" : "";
        if (!vaultPath.StartsWith(prefix, StringComparison.Ordinal) || !vaultPath.EndsWith(Extension, StringComparison.Ordinal))
        {
            return null;
        }

        var name = vaultPath[prefix.Length..^Extension.Length];
        return name.Contains('/') ? null : Wikilink.TryId(name);
    }

    public static string PathOf(WorkItemId id, string notesFolder)
    {
        ArgumentNullException.ThrowIfNull(id);
        return Folder(notesFolder) is { Length: > 0 } folder ? $"{folder}/{id.Value}{Extension}" : id.Value + Extension;
    }

    private static string Folder(string notesFolder) =>
        string.Join('/', (notesFolder ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries));
}
