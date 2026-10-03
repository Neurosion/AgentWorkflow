using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using static AgentWorkflow.Domain.WorkItems.WorkItemChange;
using K = AgentWorkflow.Infrastructure.Obsidian.Reading.NoteKeys;

namespace AgentWorkflow.Infrastructure.Obsidian.Writing;

// One PATCH per touched field, valued from the item's final state, so repeated changes to a field coalesce.
// status goes last: it is the commit marker a torn write is reconciled against.
internal static class NotePatchPlan
{
    private enum Rank
    {
        Section,
        Title,
        Scope,
        Priority,
        Assignee,
        Custom,
        Activities,
        Relations,
        Lease,
        Transitions,
        Status,
    }

    public static Outcome<IReadOnlyList<PatchInstruction>> For(WorkItem item, MarkdownNote note)
    {
        var sections = item.PendingChanges.OfType<SectionReplaced>().Select(s => s.Section).Distinct().ToList();
        var kinds = item.PendingChanges.OfType<RelationsReplaced>().Select(r => r.Kind).Distinct().ToList();
        if (NoteLayout.Check(sections, kinds) is { Count: > 0 } rejected)
        {
            return Outcome.Fail<IReadOnlyList<PatchInstruction>>(rejected);
        }

        var fields = item.PendingChanges.Select(change => Field(item, change)).OfType<(Rank Rank, string Key, JsonNode? Value)>()
            .DistinctBy(f => f.Key)
            .OrderBy(f => f.Rank)
            .Select(f => PatchInstruction.Frontmatter(f.Key, PatchOperation.Replace, f.Value, createTargetIfMissing: true));
        var h1 = note.TitleHeading ?? item.Id.Value;
        var missing = sections.Any(s => Existing(note, s) is null);
        IEnumerable<PatchInstruction> title = missing && note.TitleHeading is null
            ? [PatchInstruction.Heading([h1], PatchOperation.Replace, "", createTargetIfMissing: true)]
            : [];
        return Outcome.Ok<IReadOnlyList<PatchInstruction>>([.. title, .. sections.Select(s => Section(item, note, h1, s)), .. fields]);
    }

    private static (Rank, string, JsonNode?)? Field(WorkItem item, WorkItemChange change) => change switch
    {
        TitleSet => (Rank.Title, K.Title, item.Title),
        ScopeSet => (Rank.Scope, K.Scope, NoteValues.Scope(item.Scope)),
        PrioritySet => (Rank.Priority, K.Priority, item.Priority),
        AssigneeSet => (Rank.Assignee, K.Assignee, item.Assignee?.Value),
        FieldSet f => (Rank.Custom, f.Name, item.Fields.TryGetValue(f.Name, out var value) ? value.ToJson() : null),
        ActivityAppended or ActivityResolved => (Rank.Activities, K.Activities, NoteValues.Activities(item.Activities)),
        RelationsReplaced r => (Rank.Relations, r.Kind.Value, NoteValues.Links(item.Relations.Where(x => x.Kind == r.Kind).Select(x => x.Target))),
        LeaseSet => (Rank.Lease, K.Lease, NoteValues.Lease(item.Lease)),
        TransitionAppended => (Rank.Transitions, K.Transitions, NoteValues.Transitions(item.Transitions)),
        StateSet => (Rank.Status, K.Status, item.State.Value),
        _ => null,
    };

    // A section the note lacks is created under its H1 (added first to a hand-made note without one): a heading
    // PATCH creates a missing target at its path depth, and the reader only sees level-2 sections.
    private static PatchInstruction Section(WorkItem item, MarkdownNote note, string h1, SectionName name)
    {
        var existing = Existing(note, name);
        IReadOnlyList<string> path = existing?.Path ?? [h1, name.Value];
        var content = SectionText.Escape(item.Sections[name], existing?.Level ?? NoteRenderer.SectionLevel);
        return PatchInstruction.Heading(path, PatchOperation.Replace, content, createTargetIfMissing: existing is null);
    }

    private static NoteSection? Existing(MarkdownNote note, SectionName name) =>
        note.Sections.FirstOrDefault(s => s.Level == NoteRenderer.SectionLevel && s.Name == name.Value);
}
