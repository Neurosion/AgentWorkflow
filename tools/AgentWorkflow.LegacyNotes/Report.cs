using System.Text;
using System.Text.Json;

namespace AgentWorkflow.LegacyNotes;

public static class NoteStatus
{
    public const string Changed = "changed";
    public const string Unchanged = "unchanged";
    public const string NotMigratable = "not-migratable";

    // A note with no `state` key: a store bookkeeping note, not an item. Left alone and not counted as a decode failure.
    public const string NotAnItem = "not-an-item";
}

// One listed note. Token and NewText are what `apply` writes: the report is the only input of a real run.
public sealed record NoteReport(
    string Id, long Token, string Status, string? Reason, IReadOnlyList<NoteChange> Changes, int LogEntries, string? NewText, string? Diff);

// An item whose parent does not decode today. NewParent is the same id: the parent keeps its id and decodes once it is migrated.
public sealed record OrphanRow(string Id, string OldParent, string NewParent, string ParentStatus);

public sealed record MigrationReport(
    string Folder, DateTimeOffset At, int Listed, int Changed, int Unchanged, int NotMigratable, int NotAnItem,
    int LegacyNotes, int DecodeFailures, IReadOnlyList<NoteReport> Notes, IReadOnlyList<OrphanRow> Orphans)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // Ids of changed notes whose new text exceeds the store's note limit; the store would refuse to write them.
    public IReadOnlyList<string> OverNoteLimit() =>
        Notes.Where(n => n.NewText is not null && Encoding.UTF8.GetByteCount(n.NewText) > AgentWorkflow.Stores.Obsidian.ObsidianStoreModule.MaxNoteBytes).Select(n => n.Id).ToList();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static MigrationReport? FromJson(string json) => JsonSerializer.Deserialize<MigrationReport>(json, Json);

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Legacy note migration report").AppendLine();
        sb.AppendLine($"- Folder: `{Folder}`").AppendLine($"- At: {At:O}");
        sb.AppendLine($"- Listed: {Listed}; changed {Changed}, unchanged {Unchanged}, not migratable {NotMigratable}, not an item {NotAnItem}");
        sb.AppendLine($"- Notes holding `transitions` before: {LegacyNotes}; notes the store cannot decode before: {DecodeFailures}");
        sb.AppendLine($"- Writes `apply` will make: {Changed} (one token-checked write per changed note; 0 wholesale writes)").AppendLine();

        sb.AppendLine("## Orphans").AppendLine();
        sb.AppendLine($"{Orphans.Count} items name a parent the store cannot decode.").AppendLine();
        if (Orphans.Count > 0)
        {
            sb.AppendLine("| Item | Old parent | New parent | Parent |").AppendLine("|---|---|---|---|");
            foreach (var o in Orphans) sb.AppendLine($"| {o.Id} | {o.OldParent} | {o.NewParent} | {o.ParentStatus} |");
            sb.AppendLine();
        }

        sb.AppendLine("## Not migratable").AppendLine();
        foreach (var n in Notes.Where(n => n.Status == NoteStatus.NotMigratable)) sb.AppendLine($"- {n.Id}: {n.Reason}");
        sb.AppendLine();

        sb.AppendLine("## Prose-to-list").AppendLine();
        foreach (var n in Notes)
            foreach (var c in n.Changes.Where(c => c.Kind == ProseToList.Kind))
                sb.AppendLine($"### {n.Id}").AppendLine().AppendLine("Before:").AppendLine("```").AppendLine(c.Before).AppendLine("```")
                    .AppendLine("After:").AppendLine("```").AppendLine(c.After).AppendLine("```").AppendLine();

        sb.AppendLine("## Diffs").AppendLine();
        foreach (var n in Notes.Where(n => n.Status == NoteStatus.Changed))
            sb.AppendLine($"### {n.Id} (token {n.Token})").AppendLine().AppendLine("```diff").AppendLine(n.Diff).AppendLine("```").AppendLine();
        return sb.ToString();
    }
}
