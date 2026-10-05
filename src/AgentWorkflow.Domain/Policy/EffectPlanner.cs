using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// A fired transition's effects → commands on each matching target. Every effect evaluates and every value is
// checked before any command runs, so a failure changes nothing. Returns the changed related items in write order
// (children, siblings, parent); changes to the item itself stay on it for the caller's commit write.
public sealed class EffectPlanner(WorkflowPolicy policy)
{
    public Outcome<IReadOnlyList<WorkItem>> Plan(
        WorkflowDefinition def, TransitionDefinition fired, EffectScope scope, ActorId actor, OperationId op, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(fired);
        ArgumentNullException.ThrowIfNull(scope);
        var violations = new List<Violation>();
        var values = Evaluate(def, fired, scope, violations);

        var request = new Request(def, scope, actor, op, now);
        var commands = new List<Action>();
        var changed = new HashSet<WorkItemId>();
        var planned = new Dictionary<WorkItemId, StateName>();
        foreach (var ((id, field), (target, value)) in values)
        {
            if (Command(request, target, field, value, planned, violations) is { } command)
            {
                commands.Add(command);
                changed.Add(id);
            }
        }

        foreach (var (target, record) in Records(def, fired, scope))
        {
            if (!Recorded(target, record, scope.Item.Id))
            {
                commands.Add(() => target.AppendActivity(record.Kind, record.Outcome, record.Note, actor, now, @ref: new ActivityRef(scope.Item.Id.Value)));
                changed.Add(target.Id);
            }
        }

        if (commands.Count > 0)
        {
            violations.AddRange(PlannedGates(def, scope, planned));
        }

        if (violations.Count > 0)
        {
            return Outcome.Fail<IReadOnlyList<WorkItem>>(violations);
        }

        commands.ForEach(c => c());
        var related = scope.Related.Where(r => changed.Contains(r.Id)).ToList();

        // An effect overrides the holder's claim; the holder's next write fails on the lost lease and it re-claims.
        related.Where(r => r.Lease is not null).ToList().ForEach(r => r.Release());
        return Outcome.Ok<IReadOnlyList<WorkItem>>(related.AsReadOnly());
    }

    private static Dictionary<(WorkItemId Target, ItemField Field), (WorkItem Target, JsonNode? Value)> Evaluate(
        WorkflowDefinition def, TransitionDefinition fired, EffectScope scope, List<Violation> violations)
    {
        var values = new Dictionary<(WorkItemId, ItemField), (WorkItem, JsonNode?)>();
        foreach (var effect in fired.Effects)
        {
            foreach (var target in Matching(def, scope, effect))
            {
                var data = scope.Data(target);
                foreach (var (field, expression) in effect.Set)
                {
                    switch (expression.Evaluate(data))
                    {
                        case Outcome<JsonNode?>.Failed failed:
                            violations.AddRange(failed.Violations.Select(v => Reject(target, field, v.Message)));
                            break;
                        case Outcome<JsonNode?>.Ok { Value: var value } when values.TryGetValue((target.Id, field), out var earlier):
                            if (!JsonNode.DeepEquals(earlier.Item2, value))
                            {
                                violations.Add(Reject(target, field, $"effects set both {Show(earlier.Item2)} and {Show(value)}."));
                            }

                            break;
                        case Outcome<JsonNode?>.Ok { Value: var value }:
                            values[(target.Id, field)] = (target, value);
                            break;
                    }
                }
            }
        }

        return values;
    }

    private static IEnumerable<(WorkItem Target, RecordPayload Record)> Records(WorkflowDefinition def, TransitionDefinition fired, EffectScope scope) =>
        fired.Effects.Where(e => e.Record is not null)
            .SelectMany(e => Matching(def, scope, e).Select(t => (t, e.Record!)))
            .DistinctBy(x => (x.t.Id, x.Item2));

    // An open record of the same kind from the same item already stands, so a re-fired transition adds nothing.
    private static bool Recorded(WorkItem target, RecordPayload record, WorkItemId source) =>
        target.Activities.Any(a => !a.IsResolved && a.Kind == record.Kind && a.Ref?.Value == source.Value);

    private static IEnumerable<WorkItem> Matching(WorkflowDefinition def, EffectScope scope, EffectDefinition effect) =>
        scope.Resolve(effect)
            .Where(t => effect.Types.Count == 0 || effect.Types.Contains(t.Type))
            .Where(t => effect.States is null
                || (def.TypeOf(t.Type) is Outcome<ItemTypeDefinition>.Ok { Value: var type } && effect.States.Resolve(type).Contains(t.State)));

    // Null when the value is already there or invalid (then a violation is added).
    private Action? Command(
        Request request, WorkItem target, ItemField field, JsonNode? value, Dictionary<WorkItemId, StateName> planned, List<Violation> violations)
    {
        if (request.Def.TypeOf(target.Type) is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            violations.Add(Reject(target, field, $"type '{target.Type}' is not declared."));
            return null;
        }

        if (field == ItemField.Status)
        {
            return Status(request, target, type, value, planned, violations);
        }

        if (field == ItemField.Assignee)
        {
            var role = Text(value) is { } name && !string.IsNullOrWhiteSpace(name) ? new RoleName(name) : null;
            if (value is not null && (role is null || !type.IsAssignable(role)))
            {
                violations.Add(Reject(target, field, $"{Show(value)} is not a role owning a stage of type '{type.Name}'."));
                return null;
            }

            return role == target.Assignee ? null : () => target.Assign(role);
        }

        if (field == ItemField.Priority)
        {
            int? priority = null;
            if (value is not null)
            {
                if (value is not JsonValue number || number.GetValueKind() != JsonValueKind.Number
                    || !int.TryParse(number.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
                {
                    violations.Add(Reject(target, field, $"{Show(value)} is not an integer."));
                    return null;
                }

                priority = parsed;
            }

            return priority == target.Priority ? null : () => target.SetPriority(priority);
        }

        if (request.Def.Field(field.Value) is { } declared)
        {
            return Custom(target, declared, value, violations);
        }

        violations.Add(Reject(target, field, "the field is not settable."));
        return null;
    }

    private static Action? Custom(WorkItem target, FieldDefinition declared, JsonNode? value, List<Violation> violations)
    {
        FieldValue? next = null;
        if (value is not null)
        {
            if (FieldValue.From(declared, value) is not Outcome<FieldValue>.Ok ok)
            {
                violations.Add(Reject(target, new ItemField(declared.Name), $"{Show(value)} is not a valid {declared.Type.ToString().ToLowerInvariant()}."));
                return null;
            }

            next = ok.Value;
        }

        target.Fields.TryGetValue(declared.Name, out var current);
        return next == current ? null : () => target.SetField(declared.Name, next);
    }

    private Action? Status(
        Request request, WorkItem target, ItemTypeDefinition type, JsonNode? value, Dictionary<WorkItemId, StateName> planned, List<Violation> violations)
    {
        if (Text(value) is not { } name || string.IsNullOrWhiteSpace(name) || !type.IsDeclared(new StateName(name)))
        {
            violations.Add(Reject(target, ItemField.Status, $"{Show(value)} is not a state of type '{type.Name}'."));
            return null;
        }

        var to = new StateName(name);
        if (to == target.State)
        {
            return null;
        }

        var evaluated = policy.EvaluateEffect(request.Def, request.Scope.ContextOf(target), to, request.Now);
        if (evaluated is Outcome<TransitionDefinition>.Failed failed)
        {
            violations.AddRange(failed.Violations.Select(v => new Violation(v.Code, $"Effect on '{target.Id}' field '{ItemField.Status}': {v.Message}", target.Id.Value)));
            return null;
        }

        var keepAssignee = evaluated is Outcome<TransitionDefinition>.Ok { Value.KeepAssignee: true };
        planned[target.Id] = to;
        return () => target.ApplyTransition(to, WorkflowRoles.System, request.Actor, request.Now, request.Op, request.Scope.Item.Id, keepAssignee);
    }

    // The plan never writes a state reconcile would block: the item and its parent over their planned children.
    private static IEnumerable<Violation> PlannedGates(WorkflowDefinition def, EffectScope scope, Dictionary<WorkItemId, StateName> planned)
    {
        WorkItem Planned(WorkItem w) =>
            planned.TryGetValue(w.Id, out var state) ? new WorkItem(w.Id, w.Type, w.Title, state, w.Parent, w.Origin, transitions: w.Transitions) : w;

        var item = scope.Item;
        IEnumerable<Violation> own = Rollups.GateViolations(def, new ItemContext(item, children: scope.Children.Select(Planned)), item.State);
        if (scope.Parent is not { } parent)
        {
            return own;
        }

        var plannedParent = Planned(parent);
        return
        [
            .. own,
            .. Rollups.GateViolations(def, new ItemContext(plannedParent, children: [item, .. scope.Siblings.Select(Planned)]), plannedParent.State),
        ];
    }

    private static string? Text(JsonNode? value) =>
        value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static string Show(JsonNode? value) => value?.ToJsonString() ?? "null";

    private static Violation Reject(WorkItem target, ItemField field, string reason) =>
        new(ViolationCode.Rejected, $"Effect on '{target.Id}' field '{field}': {reason}", target.Id.Value);

    private sealed record Request(WorkflowDefinition Def, EffectScope Scope, ActorId Actor, OperationId Op, DateTimeOffset Now);
}
