using System.Text.Json.Serialization;

namespace AgentWorkflow.Application.Views;

public sealed record ReportLeaseView(string Holder, DateTimeOffset Expires, bool Live);

// Only the caller's own moves, so no roles. To is null for a side action: it never moves the item.
// Blockers: what the item's current state stops, judged without output; item-wide reconcile blocks are on the item, not repeated here.
// Requires: what the submit itself must carry; null when it needs nothing.
public sealed record MoveView(
    string Trigger, string? To, bool Permitted, IReadOnlyList<ViolationView> Blockers, RequiresView? Requires, bool? Side = null);

// Shape: the schema as compact text; omitted when null so a missing shape adds nothing to the payload.
// Binds: the output properties stored as item parts (property, part, mode); MoveData: the other properties, read but never stored.
public sealed record RequiresView(string? Schema, IReadOnlyList<string> Fields, WhenView? When, IReadOnlyList<AgentWorkflow.Core.Contracts.MoveBind> Binds, IReadOnlyList<string> MoveData,
    IReadOnlyList<string>? EntryTypes = null, IReadOnlyList<string>? EntryFields = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Shape = null);

// Trigger: the move that wrote the entry. Changes: per part marked `aw-history`, what the move changed; null when none.
public sealed record HistoryView(string From, string To, string Role, string Actor, DateTimeOffset At, string? Cause,
    string? Trigger = null, IReadOnlyDictionary<string, AgentWorkflow.Core.Contracts.PartChange>? Changes = null);

public sealed record TypeCountsView(string Type, IReadOnlyDictionary<string, int> States);

public sealed record LeasedItemView(string Id, string Type, string State, string Holder, DateTimeOffset Expires);

public sealed record ItemTransitionView(string Item, string From, string To, string Role, string Actor, DateTimeOffset At);

// Truncated: more than MaxItems matched; every figure covers only the items scanned.
public sealed record WorkflowSummaryView(
    bool Truncated,
    int Scanned,
    IReadOnlyList<TypeCountsView> Counts,
    IReadOnlyList<LeasedItemView> LiveLeases,
    IReadOnlyList<LeasedItemView> ExpiredLeases,
    IReadOnlyList<ItemTransitionView> Transitions);

public sealed record StateView(string Name, string Kind, IReadOnlyList<string> Classes);

public sealed record SelectorView(string? Class, IReadOnlyList<string>? States);

public sealed record WhenView(string Field, string Value);

public sealed record GuardView(string Name, IReadOnlyList<string> Args);

// Set: field → literal JSON, or null when the value is computed.
public sealed record EffectView(string Target, IReadOnlyList<string> Types, SelectorView? States, IReadOnlyDictionary<string, string?> Set);

// One row per distinct move: From lists every state it leaves from, so moves identical but for their origin are one row.
// To is null with ReturnToOrigin (back to the state the item was in before entering From) and for a side action (it never
// moves the item). Roles is ["everyone"] when every declared role may fire it. ReturnToOrigin and Side are null unless true,
// Output lists only the non-empty key groups, and Guards and Effects are null in the outline: all keep the payload small.
public sealed record TransitionView(
    IReadOnlyList<string> From,
    string? To,
    bool? ReturnToOrigin,
    string Trigger,
    IReadOnlyList<string> Roles,
    WhenView? When,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Output,
    bool? Side = null,
    bool? WhenBlocked = null,
    IReadOnlyList<GuardView>? Guards = null,
    IReadOnlyList<EffectView>? Effects = null);

// To is the claimed state, equal to State for a claim that only takes the lease.
public sealed record ClaimReportView(
    string State,
    string To,
    IReadOnlyList<string> Roles,
    string Lease,
    IReadOnlyList<string> Projection,
    IReadOnlyList<string> ParentProjection,
    IReadOnlyList<GuardView> Guards);

public sealed record GateView(IReadOnlyList<string> To, IReadOnlyList<string> Children, string Quantifier, SelectorView States, int Min);

public sealed record AdvanceView(string Child, SelectorView States, string Trigger);

public sealed record DerivedView(string Name, string? State, IReadOnlyList<string> Conditions);

public sealed record TypeView(
    string Name,
    string? IdPrefix,
    string Initial,
    bool FileScope,
    IReadOnlyList<StateView> States,
    IReadOnlyList<TransitionView> Transitions,
    IReadOnlyList<ClaimReportView> Claims,
    IReadOnlyList<GateView> Gates,
    IReadOnlyList<AdvanceView> Advances,
    IReadOnlyList<DerivedView> Derived,
    IReadOnlyList<string> Children);

public sealed record WorkflowView(string Id, string? FindingType, IReadOnlyList<TypeView> Types);

// The default get_workflow payload: shape only. Guards, effects, gates, advances and derived rules stay in the full view.
public sealed record StateOutlineView(string Name, string Kind);

public sealed record ClaimOutlineView(string State, IReadOnlyList<string> Roles, IReadOnlyList<string> Projection, IReadOnlyList<string> ParentProjection);

public sealed record TypeOutlineView(
    string Name,
    string? IdPrefix,
    string Initial,
    bool FileScope,
    IReadOnlyList<StateOutlineView> States,
    IReadOnlyList<ClaimOutlineView> Claims,
    IReadOnlyList<TransitionView> Transitions);

// What get_workflow answers with no type: names only, so the caller picks one type to read.
public sealed record TypeIndexView(string Name, string? IdPrefix, string Initial, bool FileScope, IReadOnlyList<string> States);

public sealed record WorkflowIndexView(string Id, string? FindingType, string Detail, IReadOnlyList<TypeIndexView> Types);

public sealed record WorkflowOutlineView(string Id, string? FindingType, string Detail, IReadOnlyList<TypeOutlineView> Types);

public sealed record DiagramView(string Type, string Mermaid);

public sealed record WorkflowDiagramsView(string Id, IReadOnlyList<DiagramView> Diagrams);

// Kind: dangling-relation | unknown-parent. Target is the unresolved id; Relation names the link kind (dangling-relation only).
public sealed record RelationFindingView(string Kind, string Item, string ItemState, string? Target, string? Relation);

// Truncated: more than MaxItems matched; only the items scanned were checked.
public sealed record RelationCheckView(bool Truncated, int Scanned, IReadOnlyList<RelationFindingView> Findings);
