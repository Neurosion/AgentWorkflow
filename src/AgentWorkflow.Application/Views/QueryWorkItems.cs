using AgentWorkflow.Application.Primitives;

namespace AgentWorkflow.Application.Views;

// All predicates are ANDed. Fields: system field → value. Parts: part name → value (a scalar equals it, a list contains it).
// Relations: kind → target id. Match: part name → regex over the part's text.
public sealed record WorkItemFilter(
    IReadOnlyDictionary<string, string>? Fields = null,
    IReadOnlyDictionary<string, string>? Parts = null,
    IReadOnlyDictionary<string, string>? Relations = null,
    IReadOnlyDictionary<string, string>? Match = null);

// Ready: only work the caller could claim now, in claim order. SentBack: only items with review send-backs in From..To.
// GroupBy (type, state, parent, or stage with SentBack) returns counts instead of rows.
public sealed record WorkItemSearch(
    WorkItemFilter Filter, bool Ready = false, bool SentBack = false,
    DateTimeOffset? From = null, DateTimeOffset? To = null, string? GroupBy = null);

// Held is set only for Ready, SendBacks only for SentBack.
public sealed record WorkItemRow(string Id, string Type, string? Label, string State, string? Parent, bool? Held, int? SendBacks);

public sealed record GroupCount(string Type, string Key, int Count);

// Exactly one of Items and Counts is set. Truncated: the cap stopped the scan, so figures cover only part of the store.
// Unreadable: items the scan found but could not decode (code corrupt-item, target the id); they are in neither Items nor Counts,
// and Warning says so. Both are absent when nothing was unreadable.
public sealed record QueryResult(
    IReadOnlyList<WorkItemRow>? Items, IReadOnlyList<GroupCount>? Counts, bool Truncated,
    IReadOnlyList<ViolationView>? Unreadable = null, string? Warning = null);
