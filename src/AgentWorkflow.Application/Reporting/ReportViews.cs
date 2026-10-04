using AgentWorkflow.Application.Reading;

namespace AgentWorkflow.Application.Reporting;

public sealed record ReportLeaseView(string Holder, DateTimeOffset Expires, bool Live);

// Blockers: what the item's current state stops, judged without output. Requires: what the submit itself must carry.
public sealed record MoveView(
    string Trigger, string To, IReadOnlyList<string> Roles, bool Permitted, IReadOnlyList<ViolationView> Blockers, RequiresView Requires);

public sealed record RequiresView(string? Schema, IReadOnlyList<string> Fields, WhenView? When, IReadOnlyList<string> Keys);

public sealed record HistoryView(string From, string To, string Role, string Actor, DateTimeOffset At, string? Cause);

public sealed record ItemStateView(
    string Id,
    string Type,
    string Title,
    string State,
    string? Stage,
    ReportLeaseView? Lease,
    string? Assignee,
    int? Priority,
    string Role,
    IReadOnlyList<MoveView> Moves,
    IReadOnlyList<ViolationView>? ClaimBlockers,
    IReadOnlyList<ChildView> Children,
    IReadOnlyList<HistoryView> History);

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

// A send-back is a review activity with outcome findings. Stage is the state the review left; unknown when no transition shares its timestamp.
public sealed record StageSendBacks(string Type, string Stage, int Count);

public sealed record ItemSendBacks(string Id, int Count);

// Truncated: more than MaxItems matched; every figure covers only the items scanned.
public sealed record SendBacksReport(IReadOnlyList<StageSendBacks> ByStage, IReadOnlyList<ItemSendBacks> ByItem, bool Truncated);

public sealed record StateView(string Name, string Kind, IReadOnlyList<string> Classes);

public sealed record SelectorView(string? Class, IReadOnlyList<string>? States);

public sealed record WhenView(string Field, string Value);

public sealed record GuardView(string Name, IReadOnlyList<string> Args);

// Set: field → literal JSON, or null when the value is computed.
public sealed record EffectView(string Target, IReadOnlyList<string> Types, SelectorView? States, IReadOnlyDictionary<string, string?> Set);

// To null with ReturnToOrigin: back to the state the item was in before entering From.
public sealed record TransitionView(
    string From,
    string? To,
    bool ReturnToOrigin,
    string Trigger,
    IReadOnlyList<string> Roles,
    WhenView? When,
    IReadOnlyList<GuardView> Guards,
    IReadOnlyList<EffectView> Effects,
    OutputKeysView Output);

public sealed record OutputKeysView(
    IReadOnlyList<string> Sections,
    IReadOnlyList<string> Activities,
    IReadOnlyList<string> Resolves,
    IReadOnlyList<string> Relations,
    IReadOnlyList<string> Children);

// To is the claimed state, equal to State for a claim that only takes the lease.
public sealed record ClaimView(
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
    string? IdSuffix,
    string Initial,
    bool FileScope,
    IReadOnlyList<StateView> States,
    IReadOnlyList<TransitionView> Transitions,
    IReadOnlyList<ClaimView> Claims,
    IReadOnlyList<GateView> Gates,
    IReadOnlyList<AdvanceView> Advances,
    IReadOnlyList<DerivedView> Derived,
    IReadOnlyList<string> Children);

public sealed record WorkflowView(string Id, string FlagType, string? FindingType, IReadOnlyList<TypeView> Types);

// The default get_workflow payload: shape only. Guards, effects, gates, advances and derived rules stay in the full view.
public sealed record StateOutlineView(string Name, string Kind);

public sealed record ClaimOutlineView(string State, IReadOnlyList<string> Roles, IReadOnlyList<string> Projection, IReadOnlyList<string> ParentProjection);

// ReturnToOrigin is null unless true, and Output lists only the non-empty key groups: both keep the default payload small.
public sealed record TransitionOutlineView(
    string From,
    string? To,
    bool? ReturnToOrigin,
    string Trigger,
    IReadOnlyList<string> Roles,
    WhenView? When,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Output);

public sealed record TypeOutlineView(
    string Name,
    string? IdSuffix,
    string Initial,
    bool FileScope,
    IReadOnlyList<StateOutlineView> States,
    IReadOnlyList<ClaimOutlineView> Claims,
    IReadOnlyList<TransitionOutlineView> Transitions);

public sealed record WorkflowOutlineView(string Id, string FlagType, string? FindingType, string Detail, IReadOnlyList<TypeOutlineView> Types);

public sealed record DiagramView(string Type, string Mermaid);

public sealed record WorkflowDiagramsView(string Id, IReadOnlyList<DiagramView> Diagrams);

// Kind: dangling-relation | missing-parent | unknown-parent. Target is the unresolved id; Relation names the link kind (dangling-relation only).
public sealed record RelationFindingView(string Kind, string Item, string ItemState, string? Target, string? Relation);

// Truncated: more than MaxItems matched; only the items scanned were checked.
public sealed record RelationCheckView(bool Truncated, int Scanned, IReadOnlyList<RelationFindingView> Findings);
