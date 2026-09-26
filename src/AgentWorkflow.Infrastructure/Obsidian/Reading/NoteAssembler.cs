using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Embedded = children held inside a legacy note; they share its token.
public sealed record NoteFamily(Versioned<WorkItem> Item, IReadOnlyList<Versioned<WorkItem>> Embedded);

public sealed class NoteAssembler(LegacyNoteParser legacy, ObsidianReadingOptions reading)
{
    private readonly IReadOnlySet<RelationKind> _relations = NoteKeys.ReadableRelations(reading.RelationKinds);

    // WorkItem needs a type; stands in when none is readable, alongside a blocking violation.
    public static readonly ItemTypeName MissingType = new("missing-type");

    public NoteFamily Assemble(WorkItemId id, ConcurrencyToken token, string markdown, ChildIndex index)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(index);
        var note = MarkdownNote.Parse(markdown, reading);
        var findings = new StoreFindings();
        var noted = index.ChildrenOf(id);
        foreach (var child in index.Unreadable)
        {
            findings.Warn(ViolationCode.MalformedNote, $"Parent of '{child}' is unreadable; it may be a missing child of this item.", child.Value);
        }

        if (note.Get(NoteKeys.Type) is { } typeNode)
        {
            var type = typeNode.NonBlank() is { } t ? new ItemTypeName(t) : Missing(findings, ViolationCode.MalformedNote, $"'{NoteKeys.Type}' is not text.", id);
            var item = WorkItemNoteMapper.Map(id, type, note, noted, _relations, findings);
            return new(new(item, token, findings.ToReport()), []);
        }

        return AssembleLegacy(id, token, note, noted, findings);
    }

    private NoteFamily AssembleLegacy(WorkItemId id, ConcurrencyToken token, MarkdownNote note, IReadOnlyList<WorkItemId> noted, StoreFindings findings)
    {
        findings.Warn(ViolationCode.LegacyFormat, "Note has no 'type'; read in the legacy layout.", id.Value);
        var type = legacy.TypeOf(id) ?? Missing(findings, ViolationCode.UndeclaredType, "No legacy type pattern matches this id.", id);
        var children = legacy.Parse(id, note);
        foreach (var violation in children.Unparseable)
        {
            findings.Block(violation.Code, violation.Message, violation.Target);
        }

        foreach (var link in children.Links.Where(l => !noted.Contains(l)))
        {
            findings.Block(ViolationCode.LegacyUnparseable, $"Link [[{link}]] names no note whose parent is this item.", id.Value);
        }

        var duplicated = children.Embedded.Select(c => c.Id).Where(noted.Contains).ToHashSet();
        foreach (var child in duplicated)
        {
            findings.Warn(ViolationCode.MigrationIncomplete, "Child is both embedded and a note; the embedded entry is read.", child.Value);
        }

        var item = WorkItemNoteMapper.Map(id, type, note, [.. children.Embedded.Select(c => c.Id), .. noted], _relations, findings);
        var embedded = children.Embedded.Select(c => new Versioned<WorkItem>(c, token, ChildReport(id, c.Id, duplicated))).ToList();
        return new(new(item, token, findings.ToReport()), embedded);
    }

    private static StoreReport ChildReport(WorkItemId parent, WorkItemId child, IReadOnlySet<WorkItemId> duplicated)
    {
        var findings = new StoreFindings().Warn(ViolationCode.LegacyFormat, $"Embedded in legacy note '{parent}'.", parent.Value);
        return (duplicated.Contains(child)
            ? findings.Warn(ViolationCode.MigrationIncomplete, "Child is both embedded and a note; the embedded entry is read.", child.Value)
            : findings).ToReport();
    }

    private static ItemTypeName Missing(StoreFindings findings, ViolationCode code, string message, WorkItemId id)
    {
        findings.Block(code, message, id.Value);
        return MissingType;
    }
}
