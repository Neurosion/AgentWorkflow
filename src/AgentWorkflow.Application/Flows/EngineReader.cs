using System.Globalization;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;
using AgentWorkflow.Application.Primitives;
using CoreItem = AgentWorkflow.Core.Contracts.ItemView;
using ItemView = AgentWorkflow.Application.Views.ItemView;

namespace AgentWorkflow.Application.Flows;

// The read tools over the engine: get_item, get_context and query_work_items answered from the store and its index, with the
// definition's actions and stage contexts. Nothing here writes; the claim previews are dry runs.
public sealed partial class EngineReader(
    IWorkflowService service,
    IStateStore store,
    IItemIndex index,
    IPreviewEngine preview,
    IClock clock,
    IReadOnlyList<ActionDefinition> actions,
    IReadOnlyDictionary<string, IReadOnlyList<ClaimRoute>> claims,
    IReadOnlyDictionary<string, IReadOnlyList<string>> terminal,
    IReadOnlyDictionary<string, string> initials,
    DefinitionReads reads,
    EngineReconciler reconciler)
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly string[] Groupings = ["type", "state", "parent", "stage"];

    private readonly Dictionary<string, ActionDefinition> byName = actions.GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

    // Where a move lands for this item: the transition target, the origin a return goes back to, or none for an in-place action.
    public (string? To, bool Side) Target(ItemSnapshot item, string action)
    {
        if (!byName.TryGetValue(action, out var found)) return (null, false);
        foreach (var call in found.Do ?? [])
        {
            if (call.Name == "transition" && call.Inputs?.GetValueOrDefault("to") is string to) return (to, false);
            if (call.Name == LogNames.Return)
                return (item.Fields.GetValueOrDefault(LogNames.ReturnTo) as string ?? Facet<TransitionLog>(item).Origin() ?? "(unresolved)", false);
        }
        return (null, true);
    }

    // ---- get_item ----------------------------------------------------------------------------------------------------

    public async Task<Outcome<ItemView>> GetItem(
        string? id, bool includeTerminal, DateTimeOffset? from, DateTimeOffset? to, string role, string actor, CancellationToken ct)
    {
        if (ReportRange.Parse(from, to) is Outcome<ReportRange>.Failed badRange) return Outcome.Fail<ItemView>(badRange.Violations);
        if (WorkItemId.Create(id) is Outcome<WorkItemId>.Failed badId) return Outcome.Fail<ItemView>(badId.Violations);
        var range = ((Outcome<ReportRange>.Ok)ReportRange.Parse(from, to)).Value;

        var read = await service.GetItem(id!, role, actor, ct);
        if (!read.IsOk) return Outcome<ItemView>.Fail(read.Violation!.Code == "unknown-item" ? NotFound(id!) : read.Violation);
        var view = read.Value!;
        var item = view.Item;
        var type = Text(item, HierarchyFields.Type) ?? "";
        var now = clock.UtcNow;

        var searched = await index.Search(new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Parent] = item.Id }), ct);
        var children = searched.Items;
        var finished = includeTerminal ? [] : children.Where(IsTerminal).ToList();
        var inverse = await Inverse(item.Id, ct);
        var explained = await service.Explain(id!, role, actor, ct);
        if (!explained.IsOk) return Outcome<ItemView>.Fail(explained.Violation!);
        var found = await reconciler.Of(item, ct);
        var stored = Facet<Relations>(item).ByKind.SelectMany(k => k.Value.Select(t => new RelationView(k.Key, t)));

        var (blockers, claimWarnings) = await ClaimBlockers(item, type, role, actor, ct);
        // Role is the role the move carried; actor is the caller's identity, empty for a system move.
        return Outcome.Ok(new ItemView(
            item.Id,
            type,
            reads.LabelOf(item),
            item.State,
            Text(item, HierarchyFields.Parent),
            StageRole(type, item.State),
            Text(item, LeaseFields.ClaimedBy) is { } holder && EngineViews.LeaseExpires(item) is { } expires ? new ReportLeaseView(holder, expires, expires > now) : null,
            Text(item, LeaseFields.Assignee),
            Priority(item) is { } p ? (int)p : null,
            reads.Inline(item).Where(p => p.Key != Relations.Key).ToDictionary(StringComparer.Ordinal),
            role,
            [.. explained.Value!.Select(m => Move(item, m, found.Blocking.Count == 0))],
            new ReconcileView(ViolationView.Of(found.Blocking), ViolationView.Of([.. found.Warnings, .. searched.Unreadable])),
            blockers,
            view.Derived ?? [],
            [.. stored, .. inverse],
            [.. children.Except(finished).Select(c => new ChildView(c.Id, Text(c, HierarchyFields.Type) ?? "", c.State))],
            [.. finished.GroupBy(c => (Type: Text(c, HierarchyFields.Type) ?? "", c.State))
                .Select(g => new ChildCount(g.Key.Type, g.Key.State, g.Count()))
                .OrderBy(c => c.Type, StringComparer.Ordinal).ThenBy(c => c.State, StringComparer.Ordinal)],
            [.. Facet<TransitionLog>(item).Entries
                .Select(e => (Entry: e, At: DateTimeOffset.FromUnixTimeMilliseconds(e.At)))
                .Where(e => range.Contains(e.At))
                .Select(e => new HistoryView(e.Entry.From, e.Entry.To, e.Entry.Actor, e.Entry.ActorName, e.At, null, e.Entry.Action, e.Entry.Changes))],
            claimWarnings));
    }

    // A blocking reconcile finding stops every move; the finding is on the item, so the move's own blockers do not repeat it.
    private MoveView Move(ItemSnapshot item, MoveExplanation explained, bool itemSound)
    {
        var move = explained.Move;
        var (to, side) = Target(item, move.Action);
        return new MoveView(
            EngineViews.Trigger(move) ?? move.Event, to, itemSound && explained.Blockers.Count == 0, ViolationView.Of(explained.Blockers),
            EngineViews.RequiresOf(move), side ? true : null);
    }

    private bool IsTerminal(ItemSnapshot item) =>
        Text(item, HierarchyFields.Type) is { } type && terminal.TryGetValue(type, out var states) && states.Contains(item.State);

    // The first role whose claim takes items out of this state.
    private string? StageRole(string type, string state) =>
        ClaimActions(type, state).SelectMany(a => a.Roles).FirstOrDefault(r => r != "system");

    // The states an agent claims at or into: the from-state of each lease-taking action and the state its transition lands in.
    private HashSet<string> ClaimStages(string type)
    {
        var stages = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in actions.Where(a => (a.Type is null || a.Type == type) && a.Do?.Any(c => c.Name == "lease-take") == true))
        {
            stages.Add(a.From);
            if (a.Do!.FirstOrDefault(c => c.Name == "transition")?.Inputs?.GetValueOrDefault("to") is string to) stages.Add(to);
        }
        return stages;
    }

    private IEnumerable<ActionDefinition> ClaimActions(string type, string state) =>
        actions.Where(a => (a.Type is null || a.Type == type) && a.From == state && a.Do?.Any(c => c.Name == "lease-take") == true);

    // Blockers: null when the caller's role cannot claim from this state; empty when a claim would go through now.
    // Warnings: the preview's `before-skipped` notes, so a ready claim says which guards it could not check.
    private async Task<(IReadOnlyList<ViolationView>? Blockers, IReadOnlyList<string>? Warnings)> ClaimBlockers(ItemSnapshot item, string type, string role, string actor, CancellationToken ct)
    {
        var routes = ClaimActions(type, item.State).Where(a => a.Roles.Contains(role)).ToList();
        if (routes.Count == 0) return (null, null);
        Violation? first = null;
        foreach (var route in routes)
        {
            var tried = await preview.Preview(ClaimEvent(route.On.Name, route.On.Data, item.Id, role, actor), ct);
            if (tried.IsOk) return ([], tried.Value!.Warnings is { Count: > 0 } w ? w : null);
            first ??= tried.Violation;
        }
        return (ViolationView.Of([first!]), null);
    }

    private static Event ClaimEvent(string name, IReadOnlyDictionary<string, object?>? data, string id, string role, string actor) =>
        new(name, id, role, new Dictionary<string, object?>(data ?? new Dictionary<string, object?>()) { ["actor"] = actor });

    // A relation is stored once, on its source; the target sees it under the inverse name.
    private async Task<IReadOnlyList<RelationView>> Inverse(string id, CancellationToken ct)
    {
        var kinds = reads.Links.Where(l => l.Inverse is not null).ToList();
        if (kinds.Count == 0) return [];
        var all = await index.Find(new ItemFilter(), ct);
        var found = new List<RelationView>();
        foreach (var link in kinds)
            foreach (var source in all.Where(s => Facet<Relations>(s).Targets(link.Name).Contains(id)))
            {
                var view = new RelationView(link.Inverse!, source.Id);
                if (!found.Contains(view)) found.Add(view);
            }
        return found;
    }

    // ---- get_context -------------------------------------------------------------------------------------------------

    public async Task<Outcome<ContextView>> GetContext(string? id, string? stage, string? part, bool parent, string role, CancellationToken ct)
    {
        var parsed = WorkItemId.Create(id);
        var state = StateName.Create(stage);
        if (parsed is Outcome<WorkItemId>.Failed || state is Outcome<StateName>.Failed)
            return Outcome.Fail<ContextView>([
                .. parsed is Outcome<WorkItemId>.Failed a ? a.Violations : [],
                .. state is Outcome<StateName>.Failed b ? b.Violations : []]);

        var fetched = await store.Fetch(id!, ct);
        if (!fetched.IsOk) return Outcome.Fail<ContextView>(fetched.Violation!);
        if (fetched.Value is not { } item) return Outcome.Fail<ContextView>(NotFound(id!));
        var type = Text(item, HierarchyFields.Type) ?? "";
        if (!reads.Stages.TryGetValue(type, out var states))
            return Outcome.Fail<ContextView>(new Violation(ViolationCode.NotFound, $"Type '{type}' is not declared.", type));
        if (!states.TryGetValue(stage!, out var declared))
            return Outcome.Fail<ContextView>(new Violation(ViolationCode.NotFound, $"'{stage}' is not a stage of type '{type}'.", stage));
        if (!ClaimStages(type).Contains(stage!))
            return Outcome.Fail<ContextView>(new Violation(
                ViolationCode.Rejected,
                $"'{stage}' is not a claim stage of type '{type}'; ask for the state a claim starts at or lands in.",
                stage));
        var context = declared.For(role);

        var parentId = Text(item, HierarchyFields.Parent);
        ItemSnapshot? parentItem = null;
        if (parentId is not null)
        {
            var parentRead = await store.Fetch(parentId, ct);
            if (!parentRead.IsOk) return Outcome.Fail<ContextView>(parentRead.Violation!);
            parentItem = parentRead.Value;
        }
        if (part is not null)
        {
            var name = context.Parent.FirstOrDefault(n => string.Equals(n, part, StringComparison.Ordinal));
            var text = parent && name is not null && parentItem is not null ? reads.Text(parentItem, name) : null;
            return text is null
                ? Outcome.Fail<ContextView>(new Violation(
                    ViolationCode.PartNotReadable,
                    parent
                        ? $"Part '{part}' is not a parent part this stage declares and the parent holds."
                        : "Fetching a part needs parent=true; only parent parts are fetchable.",
                    part))
                : Outcome.Ok(new ContextView(item.Id, type, stage!, new Dictionary<string, string>(), null, [], new PartTextView(name!, text)));
        }

        var own = Present(item, context.Parts);
        var parentView = parentItem is not null && context.Parent.Count > 0
            ? new ParentContextView(parentItem.Id, [.. Present(parentItem, context.Parent).Select(p => new PartIndexEntry(p.Key, p.Value.Length))])
            : null;
        var activities = Facet<Activities>(item).Items;
        return Outcome.Ok(new ContextView(
            item.Id,
            type,
            stage!,
            own,
            parentView,
            [.. activities.Where(a => !a.IsResolved && a.Findings is { Count: > 0 }).Select(Feedback)],
            LastReview: activities.LastOrDefault(a => a.Kind == OutputWriteCommands.ReviewKind && (a.Findings is { Count: > 0 } || a.Note is not null)) is { } last
                ? Feedback(last)
                : null));
    }

    // Projection order, so the reader sees parts as the definition lists them. A list part reads one line per entry by its line
    // template. A part the item does not hold is left out.
    private Dictionary<string, string> Present(ItemSnapshot item, IReadOnlyList<string> projection)
    {
        var ordered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in projection.Distinct())
            if (reads.Text(item, name) is { } text) ordered[name] = text;
        return ordered;
    }

    private static FeedbackView Feedback(ActivityRecord a) =>
        new(a.Kind, a.Outcome, a.Actor, a.At, a.Note, [.. (a.Findings ?? []).Select(f => new FindingView(f.Title, f.Text))]);

    // ---- query_work_items --------------------------------------------------------------------------------------------

    public async Task<Outcome<QueryResult>> Query(WorkItemSearch query, string role, string actor, int max, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.Filter);
        if (Invalid(query) is { } invalid) return Outcome.Fail<QueryResult>(invalid);
        var built = Predicates(query.Filter);
        if (!built.IsOk) return Outcome.Fail<QueryResult>(built.Violations);
        var matches = built.Value!;

        List<(ItemSnapshot Item, bool Held)> hits;
        bool truncated;
        var unreadable = new List<Violation>();
        try
        {
            (hits, truncated) = query.Ready
                ? await Ready(query.Filter, matches, role, actor, max, unreadable, ct)
                : await Stored(query.Filter, matches, max, unreadable, ct);
        }
        catch (RegexMatchTimeoutException)
        {
            return Outcome.Fail<QueryResult>(new Violation(ViolationCode.Rejected, "A match pattern took too long to match.", "match"));
        }

        var range = query.SentBack ? ((Outcome<ReportRange>.Ok)ReportRange.Parse(query.From, query.To)).Value : null;
        var entries = hits
            .Select(h => (Hit: h, Backs: range is null ? [] : SendBacksIn(h.Item, range)))
            .Where(e => range is null || e.Backs.Count > 0)
            .ToList();
        var bad = unreadable.DistinctBy(v => v.Target).ToList();
        IReadOnlyList<ViolationView>? badViews = bad.Count == 0 ? null : [.. bad.Select(ViolationView.Of)];
        if (query.GroupBy is { } by)
        {
            var note = bad.Count == 0 ? null : $"Counts exclude {bad.Count} unreadable item(s): {string.Join(", ", bad.Select(v => v.Target))}.";
            return Outcome.Ok(new QueryResult(null, Group(by, entries), truncated, badViews, note));
        }

        var ordered = range is null ? entries : await BySendBacks(entries, actor, ct);
        return Outcome.Ok(new QueryResult(
            [.. ordered.Select(e => new WorkItemRow(
                e.Hit.Item.Id, Text(e.Hit.Item, HierarchyFields.Type) ?? "", reads.LabelOf(e.Hit.Item), e.Hit.Item.State,
                Text(e.Hit.Item, HierarchyFields.Parent), query.Ready ? e.Hit.Held : null, range is null ? null : e.Backs.Count))],
            null,
            truncated,
            badViews));
    }

    // Send-back rows: most send-backs first, then the claim order.
    private async Task<List<((ItemSnapshot Item, bool Held) Hit, List<ActivityRecord> Backs)>> BySendBacks(
        List<((ItemSnapshot Item, bool Held) Hit, List<ActivityRecord> Backs)> entries, string actor, CancellationToken ct)
    {
        var counts = entries.ToDictionary(e => e.Hit.Item.Id, e => e.Backs.Count, StringComparer.Ordinal);
        IReadOnlyList<OrderKey> keys = [new OrderKey("send-backs", Descending: true), .. ItemOrder.Default];
        var sorted = await ItemOrder.Sort(entries.Select(e => e.Hit.Item), keys, new OrderContext(index, actor, counts, clock), ct);
        var byId = entries.ToDictionary(e => e.Hit.Item.Id, StringComparer.Ordinal);
        var ordered = sorted.Select(i => byId[i.Id]).ToList();
        return ordered;
    }

    private static List<Violation>? Invalid(WorkItemSearch query)
    {
        var errors = new List<Violation>();
        if (!query.SentBack && (query.From is not null || query.To is not null))
            errors.Add(new(ViolationCode.Rejected, "from/to filter send-backs; set sentBack.", query.From is null ? "to" : "from"));
        if (query.SentBack && ReportRange.Parse(query.From, query.To) is Outcome<ReportRange>.Failed range) errors.AddRange(range.Violations);
        if (query.GroupBy is { } by && !Groupings.Contains(by))
            errors.Add(new(ViolationCode.Rejected, $"groupBy must be one of {string.Join(", ", Groupings)}.", "groupBy"));
        else if (query.GroupBy == "stage" && !query.SentBack)
            errors.Add(new(ViolationCode.Rejected, "groupBy stage counts send-backs; set sentBack.", "groupBy"));
        return errors.Count == 0 ? null : errors;
    }

    // Declared types only, narrowed by the indexed equalities, then every predicate on the items found. The cap bounds the answer.
    private async Task<(List<(ItemSnapshot, bool)>, bool)> Stored(
        WorkItemFilter filter, IReadOnlyList<Func<ItemSnapshot, bool>> matches, int max, List<Violation> unreadable, CancellationToken ct)
    {
        var searched = await index.Search(Narrow(filter, null), ct);
        unreadable.AddRange(searched.Unreadable);
        var found = searched.Items.Where(i => Declared(i) && matches.All(m => m(i))).ToList();
        return ([.. found.Take(max).Select(i => (i, false))], found.Count > max);
    }

    // Same queue, order and readiness test as claim_next: a dry run of the claim decides each candidate; the first route that passes takes it.
    private async Task<(List<(ItemSnapshot, bool)>, bool)> Ready(
        WorkItemFilter filter, IReadOnlyList<Func<ItemSnapshot, bool>> matches, string role, string actor, int max, List<Violation> unreadable, CancellationToken ct)
    {
        var hits = new List<(ItemSnapshot, bool)>();
        var routes = claims.GetValueOrDefault(role) ?? [];
        var scan = await ClaimQueue.Scan(routes, index, actor, Narrow(filter, null), ct, i => Declared(i) && matches.All(m => m(i)), clock);
        unreadable.AddRange(scan.Unreadable);
        foreach (var entry in scan.Entries)
        {
            var claimable = false;
            foreach (var route in entry.Routes)
                if ((await preview.Preview(ClaimEvent(route.Event, route.Data, entry.Item.Id, role, actor), ct)).IsOk) { claimable = true; break; }
            if (!claimable) continue;
            if (hits.Count == max) return (hits, true);
            hits.Add((entry.Item, Text(entry.Item, LeaseFields.ClaimedBy) == actor));
        }
        return (hits, false);
    }

    // Every item the role could claim, in claim order, with why a claim is refused now (empty = ready): the run loop's scan.
    // runBefore false (a dry run) runs no `before` command, so a veto from one is not seen.
    public async Task<IReadOnlyList<(string Item, string? Type, double? Priority, IReadOnlyList<Violation> Reasons)>> Candidates(string role, string actor, CancellationToken ct, bool runBefore = true)
    {
        var found = new List<(string, string?, double?, IReadOnlyList<Violation>)>();
        var routes = claims.GetValueOrDefault(role) ?? [];
        var scan = await ClaimQueue.Scan(routes, index, actor, null, ct, Declared, clock);
        var effective = await ItemOrder.Effective(scan.Entries.Select(e => e.Item), index, ct);
        foreach (var entry in scan.Entries)
        {
            var reasons = new List<Violation>();
            foreach (var route in entry.Routes)
            {
                var tried = await preview.Preview(ClaimEvent(route.Event, route.Data, entry.Item.Id, role, actor), ct, runBefore);
                if (tried.IsOk) { reasons.Clear(); break; }
                reasons.Add(tried.Violation!);
            }
            found.Add((entry.Item.Id, Text(entry.Item, HierarchyFields.Type), effective[entry.Item.Id], reasons));
        }
        return found;
    }

    private bool Declared(ItemSnapshot item) => Text(item, HierarchyFields.Type) is { } type && reads.Stages.ContainsKey(type);

    // One-valued equalities the index answers; the in-memory predicates re-check everything.
    private static ItemFilter Narrow(WorkItemFilter filter, string? state)
    {
        var fields = new Dictionary<string, object?>();
        foreach (var key in new[] { HierarchyFields.Type, HierarchyFields.Parent })
            if (filter.Fields?.GetValueOrDefault(key) is { } value) fields[key] = value;
        var status = filter.Fields?.GetValueOrDefault("status");
        if (state is not null && status is not null && status != state) return new ItemFilter([state], new Dictionary<string, object?> { [HierarchyFields.Type] = "\0" });
        return new ItemFilter(state is not null ? [state] : status is not null ? [status] : null, fields.Count == 0 ? null : fields);
    }

    private Outcome<IReadOnlyList<Func<ItemSnapshot, bool>>> Predicates(WorkItemFilter filter)
    {
        var made = new List<Outcome<Func<ItemSnapshot, bool>>>();
        foreach (var (name, value) in filter.Fields ?? new Dictionary<string, string>())
            made.Add(FieldPredicate(name, value));
        foreach (var (name, value) in filter.Parts ?? new Dictionary<string, string>())
            made.Add(PartPredicate(name, value));
        foreach (var (kind, target) in filter.Relations ?? new Dictionary<string, string>())
            made.Add(!string.IsNullOrWhiteSpace(kind) && WorkItemId.Create(target) is Outcome<WorkItemId>.Ok
                ? Outcome.Ok<Func<ItemSnapshot, bool>>(i => Facet<Relations>(i).Targets(kind).Contains(target, StringComparer.Ordinal))
                : Reject("Relation predicates need a kind and a target id.", kind));
        foreach (var (name, pattern) in filter.Match ?? new Dictionary<string, string>())
            made.Add(MatchPredicate(name, pattern));
        return Outcome.Combine(made);
    }

    // The fields every item has, whatever its parts.
    private static Outcome<Func<ItemSnapshot, bool>> FieldPredicate(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(name) || value is null) return Reject("Field predicates need a name and a value.", name);
        Func<ItemSnapshot, bool> equals(Func<ItemSnapshot, string?> read) => i => read(i) == value;
        return name switch
        {
            "id" => Outcome.Ok(equals(i => i.Id)),
            "type" => Outcome.Ok(equals(i => Text(i, HierarchyFields.Type))),
            "parent" => Outcome.Ok(equals(i => Text(i, HierarchyFields.Parent))),
            "status" => Outcome.Ok(equals(i => i.State)),
            "owner" => Outcome.Ok(equals(i => Text(i, LeaseFields.ClaimedBy))),
            "assignee" => Outcome.Ok(equals(i => Text(i, LeaseFields.Assignee))),
            "priority" => Outcome.Ok(equals(i => Priority(i)?.ToString(CultureInfo.InvariantCulture))),
            _ => Outcome.Fail<Func<ItemSnapshot, bool>>(new Violation(
                ViolationCode.NotSupported, $"The store cannot answer field:{name}; fields are id, type, parent, status, owner, assignee and priority, item parts go under parts.", name)),
        };
    }

    // A declared part: a scalar equals the given text, a list contains it.
    private Outcome<Func<ItemSnapshot, bool>> PartPredicate(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(name) || value is null) return Reject("Part predicates need a part name and a value.", name);
        if (!reads.Fields.Contains(name, StringComparer.Ordinal))
            return Outcome.Fail<Func<ItemSnapshot, bool>>(new Violation(ViolationCode.NotSupported, $"'{name}' is not a declared part.", name));
        return Outcome.Ok<Func<ItemSnapshot, bool>>(i => i.Fields.GetValueOrDefault(name) switch
        {
            null => false,
            string s => s == value,
            System.Collections.IEnumerable list => list.Cast<object?>().Any(e => Scalar(e) == value),
            var other => Scalar(other) == value,
        });
    }

    // Patterns come from agents: linear-time matching, a timeout as the backstop, and constructs it cannot run are refused here.
    private Outcome<Func<ItemSnapshot, bool>> MatchPredicate(string name, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(name) || !reads.Fields.Contains(name, StringComparer.Ordinal))
            return Reject("Match predicates need a declared part name.", name);
        if (pattern is null) return Reject("Pattern must not be null.", name);
        try
        {
            var regex = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, RegexTimeout);
            return Outcome.Ok<Func<ItemSnapshot, bool>>(i => reads.Text(i, name) is { } text && regex.IsMatch(text));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return Reject($"Match pattern for '{name}' is not a supported regular expression.", name);
        }
    }

    private static Outcome<Func<ItemSnapshot, bool>> Reject(string message, string? target) =>
        Outcome.Fail<Func<ItemSnapshot, bool>>(new Violation(ViolationCode.Rejected, message, target));

    private static List<ActivityRecord> SendBacksIn(ItemSnapshot item, ReportRange range) =>
        [.. Facet<Activities>(item).Items.Where(a => a.Outcome == "findings" && range.Contains(a.At))];

    private static List<GroupCount> Group(string by, List<((ItemSnapshot Item, bool Held) Hit, List<ActivityRecord> Backs)> entries) =>
    [
        .. entries
            .SelectMany(e => by == "stage"
                ? e.Backs.Select(a => (Type: Text(e.Hit.Item, HierarchyFields.Type) ?? "", Key: StageOf(e.Hit.Item, a)))
                : [(Type: Text(e.Hit.Item, HierarchyFields.Type) ?? "", Key: GroupKey(by, e.Hit.Item))])
            .GroupBy(k => k)
            .Select(g => new GroupCount(g.Key.Type, g.Key.Key, g.Count()))
            .OrderBy(c => c.Type, StringComparer.Ordinal).ThenBy(c => c.Key, StringComparer.Ordinal),
    ];

    private static string GroupKey(string by, ItemSnapshot item) => by switch
    {
        "state" => item.State,
        "parent" => Text(item, HierarchyFields.Parent) ?? "",
        _ => Text(item, HierarchyFields.Type) ?? "",
    };

    // The state the item was sent back from, read from the log entry the activity points at; "unknown" when it points at none.
    private static string StageOf(ItemSnapshot item, ActivityRecord activity)
    {
        var entries = Facet<TransitionLog>(item).Entries;
        return activity.LogEntry is { } i && i >= 0 && i < entries.Count && entries[i].Stage.Length > 0 ? entries[i].Stage : "unknown";
    }

    // ---- shared ------------------------------------------------------------------------------------------------------

    private static Violation NotFound(string id) => new(ViolationCode.NotFound, $"Work item '{id}' was not found.", id);

    private static string? Text(ItemSnapshot item, string key) => Scalar(item.Fields.GetValueOrDefault(key));

    private static string? Scalar(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        var other => other.ToString(),
    };

    private static double? Priority(ItemSnapshot item) =>
        item.Fields.GetValueOrDefault(HierarchyFields.Priority) is long or int or double or short or byte or float or decimal
            ? Convert.ToDouble(item.Fields[HierarchyFields.Priority], CultureInfo.InvariantCulture)
            : null;

    private static T Facet<T>(ItemSnapshot item) where T : IItemFacet<T> =>
        item.Read<T>() is { IsOk: true, Value: { } value } ? value : T.Empty;
}

// options null: parts are returned whole, for in-process callers (run, improve) that read an item's full text.
public sealed class EngineGetItemFlow(EngineReader reader, IActorContext session, ViewOptions? options = null) : IGetItemFlow
{
    public async Task<Outcome<ItemView>> RunAsync(string? item, bool includeTerminal, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct)
    {
        var read = await reader.GetItem(item, includeTerminal, from, to, session.Actor.Role.Value, session.Actor.Id.Value, ct);
        return read is Outcome<ItemView>.Ok ok && options is not null ? Outcome.Ok(Cut(ok.Value, options.MaxPartChars)) : read;
    }

    // Only string parts are cut; every other value, the label and get_context stay whole.
    private static ItemView Cut(ItemView view, int max)
    {
        Dictionary<string, int>? cut = null;
        var parts = new Dictionary<string, object?>(view.Parts.Count);
        foreach (var (name, value) in view.Parts)
        {
            if (value is string text && text.Length > max)
            {
                (cut ??= [])[name] = text.Length;
                parts[name] = text[..max];
            }
            else parts[name] = value;
        }

        var result = cut is null ? view : view with { Parts = parts, TruncatedParts = cut };
        return result;
    }
}

public sealed class EngineGetContextFlow(EngineReader reader, IActorContext session) : IGetContextFlow
{
    public Task<Outcome<ContextView>> RunAsync(string? item, string? stage, string? part, bool parent, CancellationToken ct) =>
        reader.GetContext(item, stage, part, parent, session.Actor.Role.Value, ct);
}

public sealed class EngineQueryFlow(EngineReader reader, IActorContext session, ReportingOptions options) : IQueryFlow
{
    public Task<Outcome<QueryResult>> RunAsync(WorkItemSearch query, CancellationToken ct) =>
        reader.Query(query, session.Actor.Role.Value, session.Actor.Id.Value, options.MaxItems, ct);
}
