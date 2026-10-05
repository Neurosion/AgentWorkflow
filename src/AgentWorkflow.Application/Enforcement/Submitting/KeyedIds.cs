using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Application.Enforcement.Submitting;

// Numbers a submit's new children. Top-level drafts (parent = the submitting item) share one reservation on it;
// a child of a new parent is numbered from 1 per suffix under that parent, whose own counter stays unwritten.
internal static class KeyedIds
{
    // Parents before children, otherwise in submitted order, so a child never needs an id its parent lacks.
    public static IReadOnlyList<int> ParentFirst(IReadOnlyList<ChildDraft> drafts)
    {
        var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < drafts.Count; i++)
        {
            if (drafts[i].Key is { } key)
            {
                indexByKey[key] = i;
            }
        }

        var order = new List<int>(drafts.Count);
        var placed = new HashSet<int>();
        var visiting = new HashSet<int>();

        void Place(int i)
        {
            if (placed.Contains(i))
            {
                return;
            }

            if (!visiting.Add(i))
            {
                throw new InvalidOperationException($"Parent cycle through entry '{drafts[i].Key}'.");
            }

            if (EntryKeys.IsPlaceholder(drafts[i].Parent) && indexByKey.TryGetValue(drafts[i].Parent.Value[1..], out var parent))
            {
                Place(parent);
            }

            visiting.Remove(i);
            placed.Add(i);
            order.Add(i);
        }

        for (var i = 0; i < drafts.Count; i++)
        {
            Place(i);
        }

        return order;
    }

    public static bool IsTopLevel(ChildDraft draft) => !EntryKeys.IsPlaceholder(draft.Parent);

    // Ids per draft index; `first` gives the reserved start per suffix for the top-level drafts.
    public static IReadOnlyDictionary<int, WorkItemId> Allocate(
        WorkItemId item,
        IReadOnlyList<ChildDraft> drafts,
        IReadOnlyList<string> suffixes,
        IReadOnlyDictionary<string, int> first)
    {
        var next = new Dictionary<string, int>(first);
        var nested = new Dictionary<(WorkItemId Parent, string Suffix), int>();
        var byIndex = new Dictionary<int, WorkItemId>();
        var byKey = new Dictionary<string, WorkItemId>(StringComparer.Ordinal);
        foreach (var i in ParentFirst(drafts))
        {
            var draft = drafts[i];
            WorkItemId id;
            if (IsTopLevel(draft))
            {
                id = ChildIds.Format(item, suffixes[i], next[suffixes[i]]++);
            }
            else
            {
                var parent = byKey[draft.Parent.Value[1..]];
                var slot = (parent, suffixes[i]);
                var n = nested.GetValueOrDefault(slot, 1);
                nested[slot] = n + 1;
                id = ChildIds.Format(parent, suffixes[i], n);
            }

            byIndex[i] = id;
            if (draft.Key is { } key)
            {
                byKey[key] = id;
            }
        }

        return byIndex;
    }
}
