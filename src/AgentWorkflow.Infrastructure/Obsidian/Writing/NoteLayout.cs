using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Reading;

namespace AgentWorkflow.Infrastructure.Obsidian.Writing;

internal static class NoteLayout
{
    // references and child are derived on read; parent is its own key, fixed at create.
    public static bool IsStored(RelationKind kind) => !kind.IsHierarchy && kind != RelationKind.References;

    // A name that can't be written back as itself is refused, never mangled.
    public static List<Violation> Check(IEnumerable<SectionName> sections, IEnumerable<RelationKind> relations) =>
    [
        .. sections.Where(s => !SectionText.IsSafeName(s))
            .Select(s => new Violation(ViolationCode.Rejected, "Section name can't be a note heading.", s.Value)),
        .. relations.Distinct().Where(k => !IsStored(k) || NoteKeys.Reserved.Contains(k.Value))
            .Select(k => new Violation(ViolationCode.Rejected, $"Relation '{k}' can't be stored as a frontmatter list.", k.Value)),
    ];
}
