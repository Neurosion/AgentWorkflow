using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// Fire loop. Select the first action (definition order) with From==item state, On match, actor in Roles, If passing.
// Run Before (bag binds As; a violation vetoes and leaves state unchanged). Run Do into a buffer and apply it atomically via the store.
// Then enqueue `moved` and `entered {state}` plus EmitEvent ops. Run After (failures recorded, no rollback).
// EmitTo ops enqueue the event against another item. A failed If on a non-initial event is silent; NoMatch (initial only) picks
// role-denied (a role-denied candidate's If passes), the first failing guard's own code (role allowed, every If failed) or no-action.
// Drain the queue; more than MaxSteps events => Violation "cascade-limit".
// A call a preview did not run. Dependent: it needs a value (an input or its `if`) that a skipped command would have produced;
// otherwise its command declares side effects.
internal sealed record SkippedCall(string Name, bool Dependent, string Phase);

// Internal planning kernel: Planner drives it over an OverlayStore; PlanningEngine is the public entry. Fire applies as it goes,
// so it is never called directly on a real store (no atomicity across items, no crash recovery).
internal sealed partial class Engine(IStateStore store, ICommandRegistry registry, IReadOnlyList<ActionDefinition> actions, EngineOptions? options = null)
{
    private const string System = "system";
    private readonly int _maxSteps = (options ?? new EngineOptions()).MaxSteps;
    private readonly IClock? _logClock = options?.LogClock;
    private readonly PartSet? _parts = options?.Parts;

    // Planning seam: when set, `after` calls are recorded here instead of run.
    internal IAfterSink? AfterSink { get; init; }

    // A read-only scan runs no `before` command.
    internal bool SkipBefore { get; init; }

    // A preview runs only `before` and `do` commands that declare no side effects; the names it skipped land in Skipped.
    internal bool DryRun { get; init; }

    internal List<SkippedCall> Skipped { get; } = [];

    // Bound to the `as:` of a skipped call in a preview. Never handed to a command: a call that would resolve it is skipped instead.
    private sealed class UnknownValue
    {
        public static readonly UnknownValue Instance = new();
    }

    private const string UnknownInput = "preview-unknown-input";

    // "before" or "do": which phase of the current action is running, so a skipped call is named for the phase it was in.
    private string _phase = "before";

    // Preview only: set once a side-effecting `before` call was skipped. Later `before` calls may depend on its change (a worktree it would
    // create), so they are skipped too and their vetoes go unchecked; a real run checks them. `do` is exempt: its calls only buffer writes,
    // and skipping them would hide what the action applies.
    private bool _afterSkip;

    private void Skip(CommandCall call, bool dependent)
    {
        var skipped = new SkippedCall(call.Name, dependent, _phase);
        if (!Skipped.Contains(skipped)) Skipped.Add(skipped);
    }

    // Times the guard evaluation of each event; null = untraced.
    internal IStepTracer? Tracer { get; init; }

    private sealed class Buffer : IWriteBuffer
    {
        public List<WriteOp> Ops { get; } = [];
        public void Add(WriteOp op) => Ops.Add(op);
    }

    private sealed class Run
    {
        public Queue<Event> Queue { get; } = new();
        public List<string> Applied { get; } = [];
        public List<AfterFailure> AfterFailures { get; } = [];
        public int Steps { get; set; }

        public Outcome<FireResult> Result() => new Outcome<FireResult>.Ok(new FireResult(Applied, Steps, AfterFailures));
    }

    public async Task<Outcome<FireResult>> Fire(Event @event, CancellationToken ct = default)
    {
        var run = new Run();
        run.Queue.Enqueue(@event);
        var failure = await Drain(run, initial: true, ct);
        return failure is null ? run.Result() : Outcome<FireResult>.Fail(failure);
    }

    // Only the first event of a Fire is `initial`.
    private async Task<Violation?> Drain(Run run, bool initial, CancellationToken ct)
    {
        while (run.Queue.Count > 0)
        {
            if (!Predicates.AtMost(++run.Steps, _maxSteps))
                return new Violation("cascade-limit", $"More than {_maxSteps} events in one cascade.");
            var queued = run.Queue.Dequeue();
            var failure = await Process(run, queued, initial, ct);
            if (failure is not null) return failure;
            initial = false;
        }
        return null;
    }

    private async Task<Violation?> Process(Run run, Event e, bool initial, CancellationToken ct)
    {
        ItemSnapshot? item;
        if (initial && e.Name == WorkflowEvents.Create)
        {
            var made = await Placeholder(e, ct);
            if (!made.IsOk) return made.Violation;
            item = made.Value;
        }
        else
        {
            var fetched = await store.Fetch(e.ItemId, ct);
            if (!fetched.IsOk) return fetched.Violation;
            item = fetched.Value;
        }
        if (item is null) return new Violation("unknown-item", $"Unknown item '{e.ItemId}'.");
        if (item.State == WorkflowEvents.NewState && e.Name != WorkflowEvents.Create) return new Violation("unknown-item", $"Unknown item '{e.ItemId}'.");

        var bag = new Dictionary<string, object?>(e.Data);
        Outcome<Selection> selected;
        Violation? unmatched = null;
        using (Tracer?.Begin(EngineSteps.Guards))
        {
            selected = await Select(item, e, bag, ct);
            if (initial && selected.Violation is null && selected.Value!.Action is null)
                unmatched = selected.Value.Refusal ?? await NoMatch(item, e, bag, ct);
        }
        if (selected.Violation is not null) return selected.Violation;
        if (selected.Value!.Action is not { } action) return unmatched;

        return await Execute(run, action, item, e.Actor, bag, ct);
    }

    // Reached only when no role-permitted candidate passed its If.
    private async Task<Violation> NoMatch(ItemSnapshot item, Event e, Dictionary<string, object?> bag, CancellationToken ct)
    {
        var candidates = Candidates(item, e).ToList();
        foreach (var denied in candidates.Where(a => !a.Roles.Contains(e.Actor)))
        {
            var pass = await PassesAll(denied.If, item, e.Actor, bag, ct);
            if (!pass.IsOk && !IsRefusal(pass.Violation!)) return pass.Violation!;
            if (pass.IsOk && pass.Value)
                return new Violation(ViolationCode.RoleDenied, $"Actor '{e.Actor}' may not run '{e.Name}' in state '{item.State}'.");
        }
        var permitted = candidates.Where(a => a.Roles.Contains(e.Actor)).ToList();
        if (permitted.Count == 0) return new Violation("no-action", $"No action for '{e.Name}' in state '{item.State}'.");
        // Every failing guard is named at once, so the caller fixes them in one pass. `before` stays first-veto.
        var named = new List<string>();
        string? firstCode = null;
        var rules = new List<string>();
        foreach (var action in permitted)
            foreach (var blocker in await Blockers(action, item, e.Actor, bag, ct))
            {
                firstCode ??= blocker.Code;
                if (!named.Contains(blocker.Message)) named.Add(blocker.Message);
                foreach (var rule in blocker.Rules ?? []) if (!rules.Contains(rule)) rules.Add(rule);
            }
        var head = $"No condition passed for '{e.Name}' in state '{item.State}'.";
        var code = firstCode ?? ViolationCode.GuardFailed;
        return new Violation(code, named.Count == 0 ? head : $"{head} {string.Join(" ", named)}", Refusal: true) { Rules = rules.Count == 0 ? null : rules };
    }

    private IEnumerable<ActionDefinition> Candidates(ItemSnapshot item, Event e) =>
        actions.Where(a => a.From == item.State && AppliesTo(a, item) && Matches(a.On, e));

    private static bool AppliesTo(ActionDefinition a, ItemSnapshot item) =>
        a.Type is null || Equals(item.Fields.GetValueOrDefault(HierarchyFields.Type), a.Type);

    private static bool Matches(EventMatch m, Event e) =>
        m.Name == e.Name && (m.Data is null || m.Data.All(kv => e.Data.TryGetValue(kv.Key, out var v) && Equals(v, kv.Value)));

    // Action null = nothing matched; Violation = a predicate failed to run. Refusal = the first link guard that said no (code
    // `link-unsatisfied`, message prefixed with the action): reported on the initial event instead of the generic guard code.
    private sealed record Selection(ActionDefinition? Action, Violation? Refusal);

    private async Task<Outcome<Selection>> Select(ItemSnapshot item, Event e, Dictionary<string, object?> bag, CancellationToken ct)
    {
        Violation? refusal = null;
        foreach (var action in Candidates(item, e).Where(a => a.Roles.Contains(e.Actor)))
        {
            var pass = await PassesAll(action.If, item, e.Actor, bag, ct);
            if (!pass.IsOk && IsRefusal(pass.Violation!))
            {
                refusal ??= new Violation(pass.Violation!.Code, $"\"{Label(action)}\" refused: {pass.Violation.Message}") { Rules = pass.Violation.Rules };
                continue;
            }
            if (!pass.IsOk) return Outcome<Selection>.Fail(pass.Violation!);
            if (pass.Value) return new Outcome<Selection>.Ok(new Selection(action, null));
        }
        return new Outcome<Selection>.Ok(new Selection(null, refusal));
    }

    internal const string LinkRefusal = "link-unsatisfied";

    private static bool IsRefusal(Violation v) => v.Code == LinkRefusal;

    // The author-facing name: the trigger a submit carries, else the action name.
    private static string Label(ActionDefinition action) =>
        action.On.Data?.GetValueOrDefault("trigger") is string t ? t : action.Name;

    // A guard that came from a link: a false result is a refusal naming the link.
    private async Task<Outcome<bool>> Guard(CommandCall guard, ItemSnapshot item, string actor, Dictionary<string, object?> bag, CancellationToken ct) =>
        (await Judge(guard, item, actor, bag, ct)).Pass;

    // Guard plus the reason a false answer carries (CommandResult.Why); a false link guard is a refusal instead.
    // Code: what a false answer is refused with: the command's own, else its catalog `refusal-code`, else the one GuardCodes names for it.
    private async Task<(Outcome<bool> Pass, string? Why, string Code)> Judge(CommandCall guard, ItemSnapshot item, string actor, Dictionary<string, object?> bag, CancellationToken ct)
    {
        var result = await Invoke(guard, item, actor, bag, new Buffer(), ct);
        if (!result.IsOk) return (Outcome<bool>.Fail(result.Violation!), null, ViolationCode.GuardFailed);
        if (result.Value!.Value is not bool b)
            return (Outcome<bool>.Fail("if-not-bool", $"Predicate '{guard.Name}' did not return a bool."), null, ViolationCode.GuardFailed);
        if (!b && guard.Link is { } kind) return (Outcome<bool>.Fail(new Violation(LinkRefusal, $"link \"{kind}\" is not satisfied.") { Rules = [kind] }), null, LinkRefusal);
        var code = result.Value.Code ?? (registry.Find(guard.Name) is { IsOk: true } found ? found.Value!.RefusalCode : null) ?? GuardCodes.For(guard.Name);
        return (new Outcome<bool>.Ok(b), result.Value.Why, code);
    }

    // A new root item: a placeholder in NewState carrying its type, which the type's `create` action then moves to the initial state.
    // An existing id fails `item-exists`. Only the first event of a Fire may create.
    private Task<Outcome<ItemSnapshot>> Placeholder(Event e, CancellationToken ct)
    {
        if (store is not IItemCreator creator)
            return Task.FromResult(Outcome<ItemSnapshot>.Fail("store-cannot-create", "The store does not support item creation."));
        var fields = new Dictionary<string, object?> { [HierarchyFields.Type] = e.Data.GetValueOrDefault("type") };
        return creator.Create(new ItemSnapshot(e.ItemId, WorkflowEvents.NewState, fields, 0), ct);
    }

    private async Task<Violation?> Execute(Run run, ActionDefinition action, ItemSnapshot item, string actor, Dictionary<string, object?> bag, CancellationToken ct)
    {
        _phase = "before";
        _afterSkip = false;
        if (!SkipBefore)
        {
            var veto = DryRun ? await RunReadOnly(action.Before, item, actor, bag, new Buffer(), ct) : await RunPhase(action.Before, item, actor, bag, new Buffer(), ct);
            if (veto is not null) return veto;
        }

        var buffer = new Buffer();
        _phase = "do";
        _afterSkip = false;
        var failure = DryRun ? await RunReadOnly(action.Do, item, actor, bag, buffer, ct) : await RunPhase(action.Do, item, actor, bag, buffer, ct);
        if (failure is not null) return failure;
        failure = StampCreated(item, buffer.Ops);
        if (failure is not null) return failure;
        failure = await CreateChildren(buffer.Ops, ct);
        if (failure is not null) return failure;

        var actorName = ActorName(bag);
        failure = AppendLog(action, item, actor, actorName, buffer.Ops);
        if (failure is not null) return failure;

        var applied = await store.Apply(item.Id, item.Token, buffer.Ops, ct);
        if (!applied.IsOk) return applied.Violation;

        run.Applied.Add(action.Name);
        foreach (var e in Produced(action, item.Id, item.State, applied.Value!.State, buffer.Ops, actorName))
            run.Queue.Enqueue(e);
        var settled = await EnqueueSettles(run, item, applied.Value!, buffer.Ops, actorName, ct);
        if (settled is not null) return settled;
        await RunAfter(run, action, applied.Value!, actor, bag, ct);
        return null;
    }

    // `created-at` is the engine's: an action or effect that writes it is refused, nothing is applied. The stamp goes on after the action's
    // own ops, on the root item of a create (still in NewState) and on every child the action creates; no later move rewrites it.
    private Violation? StampCreated(ItemSnapshot item, List<WriteOp> ops)
    {
        var written = ops.OfType<SetField>().Any(o => o.Name == SystemParts.CreatedAt)
            || ops.OfType<CreateItem>().Any(o => o.Fields.ContainsKey(SystemParts.CreatedAt));
        if (written)
            return new Violation("invalid-value", $"'{SystemParts.CreatedAt}' is a system field the engine stamps; an action cannot write it.", SystemParts.CreatedAt);
        if (_logClock is not { } clock) return null;
        var now = clock.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 0; i < ops.Count; i++)
            if (ops[i] is CreateItem create)
                ops[i] = create with { Fields = new Dictionary<string, object?>(create.Fields) { [SystemParts.CreatedAt] = now } };
        if (item.State == WorkflowEvents.NewState) ops.Add(new SetField(SystemParts.CreatedAt, now));
        return null;
    }

    private Violation? AppendLog(ActionDefinition action, ItemSnapshot item, string actor, string actorName, List<WriteOp> ops)
    {
        if (_logClock is not { } clock || item.State == WorkflowEvents.NewState) return null;
        var log = item.Read<TransitionLog>();
        if (!log.IsOk) return log.Violation;
        var to = ops.OfType<SetState>().LastOrDefault()?.State ?? item.State;
        var resume = action.Do?.Any(c => c.Name == LogNames.Return) ?? false;
        var entry = new LogEntry(
            action.Name, item.State, to, actor, clock.UtcNow.ToUnixTimeMilliseconds(), item.State != to && !resume, actorName,
            SendsBack(item, ops) ? item.State : "", HistoryChanges(item, ops));
        if (entry.Stage.Length > 0) StampSendBack(item, ops, log.Value!.Entries.Count);
        ops.Add(Facets.Set(log.Value!.Append(entry)));
        return null;
    }

    // For each part marked `aw-history` this move writes: what it changed against the item's current value. Null when it changed none.
    private IReadOnlyDictionary<string, PartChange>? HistoryChanges(ItemSnapshot item, List<WriteOp> ops)
    {
        if (_parts is null) return null;
        var changes = new Dictionary<string, PartChange>(StringComparer.Ordinal);
        foreach (var write in ops.OfType<SetField>().GroupBy(o => o.Name).Select(g => g.Last()))
        {
            if (_parts.Parts.GetValueOrDefault(write.Name)?.History is not { Enabled: true }) continue;
            var before = item.Fields.GetValueOrDefault(write.Name);
            var change = PartChange.Between(before, write.Value);
            if (change is not null) changes[write.Name] = change;
        }
        return changes.Count == 0 ? null : changes;
    }

    // True when this move's own writes add a review activity with findings.
    private static bool SendsBack(ItemSnapshot item, List<WriteOp> ops)
    {
        var written = ops.OfType<SetField>().LastOrDefault(o => o.Name == Activities.Key);
        if (written is null) return false;
        var before = item.Read<Activities>().Value?.Items.Count ?? 0;
        var after = Activities.Decode(written.Value);
        return after.IsOk && after.Value!.Items.Skip(before).Any(a => a.Outcome == "findings");
    }

    // Points each findings activity this move added at the log entry the move is about to write, so a reader pairs them exactly.
    private static void StampSendBack(ItemSnapshot item, List<WriteOp> ops, int entryIndex)
    {
        var at = ops.FindLastIndex(o => o is SetField f && f.Name == Activities.Key);
        var before = item.Read<Activities>().Value?.Items.Count ?? 0;
        var decoded = Activities.Decode(((SetField)ops[at]).Value);
        var stamped = decoded.Value!.Items.Select((a, i) => i >= before && a.Outcome == "findings" ? a with { LogEntry = entryIndex } : a);
        ops[at] = Facets.Set(new Activities([.. stamped]));
    }

    private static IEnumerable<Event> Produced(ActionDefinition action, string itemId, string beforeState, string afterState, IEnumerable<WriteOp> ops, string causedBy)
    {
        yield return new Event("moved", itemId, System, Data(("from", beforeState), ("to", afterState), ("action", action.Name)));
        if (beforeState != afterState)
            yield return new Event("entered", itemId, System, Data(("state", afterState)));
        foreach (var emit in ops.OfType<EmitEvent>())
            yield return new Event(emit.Name, itemId, System, emit.Data);
        foreach (var emit in ops.OfType<EmitTo>())
            yield return new Event(emit.Name, emit.ItemId, System, WithCausedBy(emit.Data, causedBy));
        foreach (var created in ops.OfType<CreateItem>())
            yield return new Event("created", created.Id, System, Data(("parent", itemId)));
    }

    // The actor whose action produced this move: its own identity, else the one it inherited through an effect.
    internal static string ActorName(IReadOnlyDictionary<string, object?> bag) =>
        bag.GetValueOrDefault("actor") as string ?? bag.GetValueOrDefault(CausedBy) as string ?? "";

    private static IReadOnlyDictionary<string, object?> WithCausedBy(IReadOnlyDictionary<string, object?> data, string causedBy)
    {
        var stamped = new Dictionary<string, object?>(data);
        if (causedBy.Length > 0) stamped[CausedBy] = causedBy;
        return stamped;
    }

    internal const string CausedBy = "caused-by";

    private static Dictionary<string, object?> Data(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value);

    private async Task RunAfter(Run run, ActionDefinition action, ItemSnapshot item, string actor, Dictionary<string, object?> bag, CancellationToken ct)
    {
        foreach (var call in action.After ?? [])
        {
            if (AfterSink is not null)
            {
                var pass = await Passes(call.If, item, actor, bag, ct);
                if (pass.IsOk && pass.Value) AfterSink.Record(new PlannedAfter(action.Name, item.Id, actor, call, bag.Where(entry => entry.Value is not UnknownValue).ToDictionary(entry => entry.Key, entry => entry.Value)));
                continue;
            }
            var result = await RunCall(call, item, actor, bag, new Buffer(), ct);
            if (result.Violation is not null)
                run.AfterFailures.Add(new AfterFailure(action.Name, call.Name, result.Violation));
        }
    }

    // Runs calls in order; the first violation stops the phase and is returned.
    private async Task<Violation?> RunPhase(IReadOnlyList<CommandCall>? calls, ItemSnapshot item, string actor, Dictionary<string, object?> bag, Buffer buffer, CancellationToken ct)
    {
        foreach (var call in calls ?? [])
        {
            var result = await RunCall(call, item, actor, bag, buffer, ct);
            if (result.Violation is not null) return result.Violation;
        }
        return null;
    }

    // Dry-run `before` and `do`: a call whose own If passes but whose command declares side effects is recorded in Skipped, not run, so its veto or writes go unseen.
    // Every later `before` call is then skipped as dependent (see _afterSkip).
    private async Task<Violation?> RunReadOnly(IReadOnlyList<CommandCall>? calls, ItemSnapshot item, string actor, Dictionary<string, object?> bag, Buffer buffer, CancellationToken ct)
    {
        foreach (var call in calls ?? [])
        {
            var found = registry.Find(call.Name);
            if (found.IsOk && found.Value!.SideEffects)
            {
                var pass = await Passes(call.If, item, actor, bag, ct);
                if (pass.Violation is { Code: UnknownInput }) { Skip(call, dependent: true); BindUnknown(call, bag); _afterSkip = _phase == "before"; continue; }
                if (!pass.IsOk) return pass.Violation;
                if (pass.Value)
                {
                    Skip(call, dependent: false);
                    BindUnknown(call, bag);
                    _afterSkip = _phase == "before";
                }
                continue;
            }
            if (_afterSkip)
            {
                var later = await Passes(call.If, item, actor, bag, ct);
                if (later.Violation is { Code: UnknownInput }) { DependentSkip(call, bag); continue; }
                if (!later.IsOk) return later.Violation;
                if (later.Value) DependentSkip(call, bag);
                continue;
            }
            var result = await RunCall(call, item, actor, bag, buffer, ct);
            if (result.Violation is not null) return result.Violation;
        }
        return null;
    }

    private static void BindUnknown(CommandCall call, Dictionary<string, object?> bag)
    {
        if (call.As is not null) bag[call.As] = UnknownValue.Instance;
    }

    // Value true = the call ran; false = skipped by its own If, or (preview) because an input or its If needs a skipped command's value.
    private async Task<Outcome<bool>> RunCall(CommandCall call, ItemSnapshot item, string actor, Dictionary<string, object?> bag, Buffer buffer, CancellationToken ct)
    {
        var pass = await Passes(call.If, item, actor, bag, ct);
        if (pass.Violation is { Code: UnknownInput }) return DependentSkip(call, bag);
        if (!pass.IsOk || !pass.Value) return pass;

        var invoked = await Invoke(call, item, actor, bag, buffer, ct);
        if (invoked.Violation is { Code: UnknownInput }) return DependentSkip(call, bag);
        if (!invoked.IsOk) return Outcome<bool>.Fail(invoked.Violation!);
        if (call.As is not null) bag[call.As] = invoked.Value!.Value;
        return new Outcome<bool>.Ok(true);
    }

    private Outcome<bool> DependentSkip(CommandCall call, Dictionary<string, object?> bag)
    {
        Skip(call, dependent: true);
        BindUnknown(call, bag);
        return new Outcome<bool>.Ok(false);
    }

    // Action-level guards are ANDed in order: the first false or error stops the rest, so it decides what is reported.
    private async Task<Outcome<bool>> PassesAll(IReadOnlyList<CommandCall>? guards, ItemSnapshot item, string actor, Dictionary<string, object?> bag, CancellationToken ct)
    {
        foreach (var guard in guards ?? [])
        {
            var pass = await Guard(guard, item, actor, bag, ct);
            if (!pass.IsOk || !pass.Value) return pass;
        }
        return new Outcome<bool>.Ok(true);
    }

    // Every `if` predicate is a read-only command: ActionChecker refuses a guard naming one with side effects at load, so a preview may run it.
    private async Task<Outcome<bool>> Passes(CommandCall? predicate, ItemSnapshot item, string actor, Dictionary<string, object?> bag, CancellationToken ct)
    {
        if (predicate is null) return new Outcome<bool>.Ok(true);
        var result = await Invoke(predicate, item, actor, bag, new Buffer(), ct);
        if (!result.IsOk) return Outcome<bool>.Fail(result.Violation!);
        return result.Value!.Value is bool b
            ? new Outcome<bool>.Ok(b)
            : Outcome<bool>.Fail("if-not-bool", $"Predicate '{predicate.Name}' did not return a bool.");
    }

    private async Task<Outcome<CommandResult>> Invoke(CommandCall call, ItemSnapshot item, string actor, Dictionary<string, object?> bag, Buffer buffer, CancellationToken ct)
    {
        var inputs = Resolve(call.Inputs, bag);
        if (!inputs.IsOk) return Outcome<CommandResult>.Fail(inputs.Violation!);
        return await registry.Invoke(call.Name, new CommandContext(WithPending(item, buffer), actor, inputs.Value!, buffer, store as IItemIndex), ct);
    }

    // Steps of one action read through the field writes earlier steps buffered, so read-modify-write facet steps compose instead of the last one winning.
    private static ItemSnapshot WithPending(ItemSnapshot item, Buffer buffer)
    {
        if (!buffer.Ops.OfType<SetField>().Any()) return item;
        var fields = new Dictionary<string, object?>(item.Fields);
        foreach (var op in buffer.Ops.OfType<SetField>()) fields[op.Name] = op.Value;
        return item with { Fields = fields };
    }

    private static Outcome<IReadOnlyDictionary<string, object?>> Resolve(IReadOnlyDictionary<string, object?>? inputs, Dictionary<string, object?> bag)
    {
        var resolved = new Dictionary<string, object?>();
        foreach (var (key, value) in inputs ?? new Dictionary<string, object?>())
        {
            if (value is string s && s.StartsWith('$'))
            {
                if (bag.GetValueOrDefault(s[1..].Split('.')[0]) is UnknownValue)
                    return Outcome<IReadOnlyDictionary<string, object?>>.Fail(UnknownInput, $"'{s}' comes from a command skipped in a preview.");
                if (!TryPath(bag, s[1..], out var found))
                    return Outcome<IReadOnlyDictionary<string, object?>>.Fail("unresolved-input", $"No value for '{s}'.");
                resolved[key] = found;
            }
            else resolved[key] = value;
        }
        return new Outcome<IReadOnlyDictionary<string, object?>>.Ok(resolved);
    }

    // `a.b.0.c`: first segment is the bag key, later ones a dictionary key or list index.
    private static bool TryPath(Dictionary<string, object?> bag, string path, out object? found)
    {
        var segments = path.Split('.');
        found = null;
        if (!bag.TryGetValue(segments[0], out var current)) return false;
        foreach (var segment in segments.Skip(1))
        {
            if (!TryStep(current, segment, out current)) return false;
        }
        found = current;
        return true;
    }

    private static bool TryStep(object? current, string segment, out object? next)
    {
        next = null;
        switch (current)
        {
            case IReadOnlyDictionary<string, object?> map:
                return map.TryGetValue(segment, out next);
            case IReadOnlyList<object?> list when int.TryParse(segment, global::System.Globalization.NumberStyles.None, null, out var i) && i < list.Count:
                next = list[i];
                return true;
            default:
                return false;
        }
    }
}
