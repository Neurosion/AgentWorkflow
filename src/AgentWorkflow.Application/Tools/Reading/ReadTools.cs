using System.ComponentModel;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Application.Flows;

namespace AgentWorkflow.Application.Tools.Reading;

[ToolSet(ToolProfile.Agent)]
public sealed class ReadTools(
    IGetItemFlow getItem,
    IQueryFlow queryWorkItems,
    IGetContextFlow getContext)
{
    [Tool(Name = ToolNames.GetItem, ReadOnly = true, Idempotent = true)]
    [Description("One item. Always: id, type, label, state. Default parts: parts (every non-section part the item holds, by part name; no section or list parts, use get_context), parent, stageRole, lease (holder, expiry, live), assignee, priority. include names the parts to send instead of the defaults: role; moves (this role's next moves, each with permitted and blockers: state checks, no output needed; and requires: output schema, its compact shape, required fields, when, allowed output keys); reconcile (item-wide report); claimBlockers (with claimWarnings); derived (derived states); relations (stored and inverse); children (open children; terminal ones are counted in finishedChildren unless includeTerminal); history (transitions, filtered by from/to).")]
    public async Task<ToolReply> GetItemAsync(
        [Description("Work item id.")] string item,
        [Description("List terminal children too instead of counting them.")] bool includeTerminal = false,
        [Description("Inclusive start of the history.")] DateTimeOffset? from = null,
        [Description("Inclusive end of the history.")] DateTimeOffset? to = null,
        [Description("Reply parts to add, by name; omit for the defaults, [] for identity only. Parts: parts, parent, stageRole, lease, assignee, priority, role, moves, reconcile, claimBlockers, derived, relations, children, history.")] string[]? include = null,
        CancellationToken ct = default)
    {
        var selection = ReplyShapes.GetItem.Select(include);
        if (!selection.IsOk)
        {
            return ToolReply.Error(selection.Violations);
        }

        var found = await getItem.RunAsync(item, includeTerminal, from, to, ct);
        var result = ToolReply.From(found, selection.Value!);
        return result;
    }

    [Tool(Name = ToolNames.QueryWorkItems, ReadOnly = true, Idempotent = true)]
    [Description("Find or count work items matching every given predicate. Returns {items: [{id, type, label, state, parent, held?, sendBacks?}], truncated}, or {counts: [{type, key, count}], truncated} with groupBy. No predicate lists every item of a declared type. ready=true keeps only items you could claim now, in claim order, with held = you hold the lease; sentBack=true keeps only items with review send-backs (outcome findings) in from..to, most first, with sendBacks = their count. groupBy: type, state, parent, or stage (send-backs per type and stage; needs sentBack). A capped scan says truncated: true. A predicate the store can't answer fails with not-supported naming it; it never returns a partial list.")]
    public async Task<ToolReply> QueryWorkItemsAsync(
        [Description("System field equality (id, type, parent, status, owner, assignee, priority), e.g. {\"type\": \"task\", \"status\": \"backlog\"}.")] Dictionary<string, string>? fields = null,
        [Description("Part name → value: a scalar part equals it, a list part contains it, e.g. {\"tags\": \"urgent\"}.")] Dictionary<string, string>? parts = null,
        [Description("Relation kind → target id, e.g. {\"depends-on\": \"PROJ-1-T1\"}.")] Dictionary<string, string>? relations = null,
        [Description("Part name → regex over the part's text (a list part one line per entry).")] Dictionary<string, string>? match = null,
        [Description("True: only items ready for you to claim, in the order claim_next takes them.")] bool ready = false,
        [Description("True: only items sent back in review.")] bool sentBack = false,
        [Description("Inclusive start of the send-back window; needs sentBack.")] DateTimeOffset? from = null,
        [Description("Inclusive end of the send-back window; needs sentBack.")] DateTimeOffset? to = null,
        [Description("Count instead of list: type, state, parent, or stage.")] string? groupBy = null,
        CancellationToken ct = default) =>
        ToolReply.Listing(await queryWorkItems.RunAsync(
            new WorkItemSearch(new WorkItemFilter(fields, parts, relations, match), ready, sentBack, from, to, groupBy), ct), "items", "counts");

    [Tool(Name = ToolNames.GetContext, ReadOnly = true, Idempotent = true)]
    [Description("The parts a stage may read: the stage's projection of the item (part name → text), plus an index (name, chars) of the parent parts the stage declares. Fetch one parent part's text with part + parent=true.")]
    public async Task<ToolReply> GetContextAsync(
        [Description("Work item id.")] string item,
        [Description("Stage, named by its state.")] string stage,
        [Description("Name of one declared parent part to fetch in full (exact match); needs parent=true.")] string? part = null,
        [Description("True with part: read from the parent item.")] bool parent = false,
        CancellationToken ct = default) =>
        ToolReply.From(await getContext.RunAsync(item, stage, part, parent, ct));
}
