using System.Text.Json;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Output map → a submit plan. Validates everything first, so a failure issues zero commands on any item.
// Top-level keys: reserved parts, section fields, and fields the action itself reads (`when`, fields-present).
public static class OutputApplier
{
    private static readonly string[] RecordKeys = [OutputKeys.Title, OutputKeys.Text];

    public static Outcome<SubmitPlan> Apply(
        WorkflowDefinition def,
        TransitionDefinition transition,
        ItemContext ctx,
        StageOutput output,
        ActorId actor,
        OperationId op,
        DateTimeOffset now)
    {
        var typeOf = def.TypeOf(ctx.Item.Type);
        if (typeOf is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return Outcome.Fail<SubmitPlan>(((Outcome<ItemTypeDefinition>.Failed)typeOf).Violations);
        }

        var plan = new Plan(def, transition, ctx, op);
        UnknownKeys(transition, output, plan);
        Resolves(transition, ctx.Item, output, now, plan);
        SectionFields(transition, output, plan);
        ActivityEntries(transition, output, actor, now, plan);
        RelationEntries(transition, output, plan);
        ChildEntries(output, plan);
        Review(transition, output, actor, now, plan);

        if (plan.Violations.Count > 0)
        {
            return Outcome.Fail<SubmitPlan>(plan.Violations);
        }

        plan.Commands.ForEach(command => command());
        return Outcome.Ok(new SubmitPlan(ctx.Item, plan.Drafts, plan.Updated) { Links = plan.Links });
    }

    private static void UnknownKeys(TransitionDefinition transition, StageOutput output, Plan plan)
    {
        var known = KnownKeys(transition);
        foreach (var key in output.Root.EnumerateObject().Select(p => p.Name).Where(k => !known.Contains(k)))
        {
            plan.Fail($"Output key '{key}' is not known to '{transition.Trigger}' from '{transition.From}'.", key);
        }
    }

    public static IReadOnlySet<string> KnownKeys(TransitionDefinition transition)
    {
        var known = new SortedSet<string>(StringComparer.Ordinal);
        if (transition.Output != OutputMap.Empty || transition.Review is not null)
        {
            known.UnionWith([OutputKeys.Activities, OutputKeys.Relations, OutputKeys.Children]);
        }

        if (transition.Output.Resolves.Any(r => r.CiteEach))
        {
            known.Add(OutputKeys.Resolved);
        }

        if (transition.Review is not null)
        {
            known.UnionWith([OutputKeys.Outcome, OutputKeys.Findings, OutputKeys.Note]);
        }

        known.UnionWith(transition.Output.Sections.Keys);
        known.UnionWith(new[] { transition.When?.Field }.OfType<string>());
        known.UnionWith(transition.Guards.Where(g => g.Name == FieldsPresentGuard.GuardName).SelectMany(g => g.Args));
        return known;
    }

    // Before appends, so this submit's own activities are never resolved by it.
    private static void Resolves(TransitionDefinition transition, WorkItem item, StageOutput output, DateTimeOffset now, Plan plan)
    {
        var cited = new List<int>();
        for (var i = 0; i < item.Activities.Count; i++)
        {
            var a = item.Activities[i];
            if (a.IsResolved || transition.Output.Resolves.FirstOrDefault(r => r.Kind == a.Kind) is not { } rule)
            {
                continue;
            }

            if (rule.CiteEach)
            {
                cited.Add(i);
            }
            else
            {
                var index = i;
                plan.Commands.Add(() => item.ResolveActivity(index, now));
            }
        }

        if (transition.Output.Resolves.Any(r => r.CiteEach))
        {
            ResolveCited(item, cited, output, now, plan);
        }
    }

    // Every open record must be named and every name must be an open record; nothing resolves otherwise.
    private static void ResolveCited(WorkItem item, List<int> open, StageOutput output, DateTimeOffset now, Plan plan)
    {
        var named = new List<string>();
        if (Part(output, OutputKeys.Resolved, declared: true, JsonValueKind.Array, plan) is { } list)
        {
            if (list.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(e.GetString())))
            {
                plan.Fail($"'{OutputKeys.Resolved}' must be a list of refs.", OutputKeys.Resolved);
                return;
            }

            named.AddRange(list.EnumerateArray().Select(e => e.GetString()!));
        }
        else if (output.TryGet(OutputKeys.Resolved, out _))
        {
            return;
        }

        var openRefs = open.ToDictionary(i => i, i => item.Activities[i].Ref?.Value);
        foreach (var (index, @ref) in openRefs.Where(p => p.Value is null || !named.Contains(p.Value)))
        {
            plan.Fail($"Open {item.Activities[index].Kind} '{@ref ?? "(no ref)"}' must be named in '{OutputKeys.Resolved}'.", OutputKeys.Resolved);
        }

        foreach (var unknown in named.Where(n => !openRefs.ContainsValue(n)))
        {
            plan.Fail($"'{unknown}' is not an open record this stage resolves.", OutputKeys.Resolved);
        }

        foreach (var index in open.Where(i => openRefs[i] is { } r && named.Contains(r)))
        {
            plan.Commands.Add(() => item.ResolveActivity(index, now));
        }
    }

    private static void SectionFields(TransitionDefinition transition, StageOutput output, Plan plan)
    {
        foreach (var (field, section) in transition.Output.Sections)
        {
            if (!output.TryGet(field, out var value))
            {
                continue;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                plan.Fail($"Section field '{field}' must be a string.", field);
                continue;
            }

            var content = value.GetString()!;
            plan.Commands.Add(() => plan.Item.ReplaceSection(section, content));
        }
    }

    private static void ActivityEntries(TransitionDefinition transition, StageOutput output, ActorId actor, DateTimeOffset now, Plan plan)
    {
        if (Part(output, OutputKeys.Activities, transition.Output.Activities.Count > 0, JsonValueKind.Array, plan) is not { } list)
        {
            return;
        }

        var i = 0;
        foreach (var entry in list.EnumerateArray())
        {
            var target = $"{OutputKeys.Activities}[{i++}]";
            var kind = NonBlank(entry, OutputKeys.Kind) is { } k ? new ActivityKind(k) : null;
            var outcome = NonBlank(entry, OutputKeys.Outcome) is { } o ? new ActivityOutcome(o) : null;
            if (kind is null || outcome is null || !transition.Output.Activities.Contains(kind))
            {
                plan.Fail($"Activity needs '{OutputKeys.Kind}' in [{string.Join(", ", transition.Output.Activities)}] and an '{OutputKeys.Outcome}'.", target);
                continue;
            }

            var note = NonBlank(entry, OutputKeys.Note);
            plan.Commands.Add(() => plan.Item.AppendActivity(kind, outcome, note, actor, now));
        }
    }

    private static void RelationEntries(TransitionDefinition transition, StageOutput output, Plan plan)
    {
        if (Part(output, OutputKeys.Relations, transition.Output.Relations.Count > 0, JsonValueKind.Object, plan) is not { } map)
        {
            return;
        }

        foreach (var property in map.EnumerateObject())
        {
            var target = $"{OutputKeys.Relations}.{property.Name}";
            var kind = string.IsNullOrWhiteSpace(property.Name) ? null : new RelationKind(property.Name);
            var ids = Ids(property.Value);
            if (kind is null || !transition.Output.Relations.Contains(kind) || ids is null)
            {
                plan.Fail($"Relations need a kind in [{string.Join(", ", transition.Output.Relations)}] and a list of ids.", target);
                continue;
            }

            plan.Link(target, kind, ids, plan.Item.Type, plan.Item.Id);
            plan.Commands.Add(() => plan.Item.SetRelations(kind, ids));
        }
    }

    private static void ChildEntries(StageOutput output, Plan plan)
    {
        if (Part(output, OutputKeys.Children, plan.Transition.Output.Children.Count > 0, JsonValueKind.Object, plan) is not { } map)
        {
            return;
        }

        foreach (var property in map.EnumerateObject())
        {
            var target = $"{OutputKeys.Children}.{property.Name}";
            var declared = plan.Transition.Output.Children.FirstOrDefault(c => c.Value == property.Name);
            if (declared is null || property.Value.ValueKind != JsonValueKind.Array)
            {
                plan.Fail($"Children need a type in [{string.Join(", ", plan.Transition.Output.Children)}] and a list of entries.", target);
                continue;
            }

            var childType = plan.TypeOf(declared);
            var i = 0;
            foreach (var entry in property.Value.EnumerateArray())
            {
                var entryTarget = $"{target}[{i++}]";
                if (ParseChild(entry, entryTarget, childType, plan.ChildKeys, plan) is not { } spec)
                {
                    continue;
                }

                if (spec.Id is { } id && plan.Ctx.Children.FirstOrDefault(c => c.Id == id && c.Parent == plan.Item.Id) is { } known)
                {
                    Update(known, childType, spec, entryTarget, plan);
                }
                else
                {
                    New(childType, spec, entryTarget, plan);
                }
            }
        }
    }

    // Only a child this stage created and nobody has moved yet may change; anything else is someone else's work.
    private static void Update(WorkItem child, ItemTypeDefinition childType, ChildSpec spec, string target, Plan plan)
    {
        if (child.Type != childType.Name || child.Origin?.Stage != plan.Transition.From || child.State != childType.Initial)
        {
            plan.Violations.Add(new(
                ViolationCode.Rejected,
                $"Child '{child.Id}' was not created by stage '{plan.Transition.From}' or has left '{childType.Initial}'.",
                child.Id.Value));
            return;
        }

        foreach (var (kind, ids) in spec.Links)
        {
            plan.Link($"{target}.{kind}", kind, ids, childType.Name, child.Id);
        }

        plan.Commands.Add(() =>
        {
            if (spec.Title is { } title)
            {
                child.Retitle(title);
            }

            if (spec.Scope is { } scope)
            {
                child.SetScope(scope);
            }

            foreach (var (kind, ids) in spec.Links)
            {
                child.SetRelations(kind, ids);
            }

            foreach (var (section, content) in spec.Sections ?? [])
            {
                child.ReplaceSection(section, content);
            }
        });
        if (!plan.Updated.Contains(child))
        {
            plan.Updated.Add(child);
        }
    }

    private static void New(ItemTypeDefinition childType, ChildSpec spec, string target, Plan plan)
    {
        if (spec.Title is not { } title)
        {
            plan.Fail($"A new child needs a '{OutputKeys.Title}'.", $"{target}.{OutputKeys.Title}");
            return;
        }

        foreach (var (kind, ids) in spec.Links)
        {
            plan.Link($"{target}.{kind}", kind, ids, childType.Name, null);
        }

        plan.Drafts.Add(new(
            childType.Name, title, childType.Initial, plan.Item.Id, new(plan.Op, plan.Transition.From),
            spec.Scope ?? FileScope.Empty, spec.Links.SelectMany(l => l.Value.Select(t => new Relation(l.Key, t))), spec.Sections ?? []));
    }

    private static void Review(TransitionDefinition transition, StageOutput output, ActorId actor, DateTimeOffset now, Plan plan)
    {
        if (transition.Review is not { } review)
        {
            return;
        }

        var outcome = output.TryGet(OutputKeys.Outcome, out var o) && o.ValueKind == JsonValueKind.String
            ? ActivityOutcome.WellKnown.FirstOrDefault(w => w.Value == o.GetString())
            : null;
        if (outcome is null)
        {
            plan.Fail($"Review needs '{OutputKeys.Outcome}' in [{ActivityOutcome.Clean}, {ActivityOutcome.Findings}].", OutputKeys.Outcome);
        }

        var entries = Part(output, OutputKeys.Findings, declared: true, JsonValueKind.Array, plan) is { } list ? list.EnumerateArray().ToList() : [];
        if (outcome == ActivityOutcome.Findings && entries.Count == 0 || outcome == ActivityOutcome.Clean && entries.Count > 0)
        {
            plan.Fail($"Outcome '{outcome}' with {entries.Count} finding(s).", OutputKeys.Findings);
        }

        string? note = null;
        if (output.TryGet(OutputKeys.Note, out var n))
        {
            note = n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()) ? n.GetString() : null;
            if (note is null)
            {
                plan.Fail($"'{OutputKeys.Note}' must be a non-blank string.", OutputKeys.Note);
            }
        }

        var records = new List<FindingRecord>();
        for (var i = 0; i < entries.Count; i++)
        {
            var target = $"{OutputKeys.Findings}[{i}]";
            switch (review.Feedback)
            {
                case FeedbackMode.ChildItems items:
                    var findingType = plan.TypeOf(items.FindingType);
                    if (ParseChild(entries[i], target, findingType, plan.ChildKeys.Skip(1).ToList(), plan) is { } spec)
                    {
                        New(findingType, spec, target, plan);
                    }

                    break;
                case FeedbackMode.ActivityRecords when Record(entries[i], target, plan) is { } record:
                    records.Add(record);
                    break;
            }
        }

        if (outcome is not null)
        {
            plan.Commands.Add(() => plan.Item.AppendActivity(review.ActivityKind, outcome, note, actor, now, records));
        }
    }

    private static FindingRecord? Record(JsonElement entry, string target, Plan plan)
    {
        var failures = plan.Violations.Count;
        if (!IsObject(entry, target, RecordKeys, plan))
        {
            return null;
        }

        var title = NonBlank(entry, OutputKeys.Title);
        var text = NonBlank(entry, OutputKeys.Text);
        if (title is null)
        {
            plan.Fail($"A finding needs a '{OutputKeys.Title}'.", $"{target}.{OutputKeys.Title}");
        }

        if (text is null)
        {
            plan.Fail($"A finding needs a '{OutputKeys.Text}'.", $"{target}.{OutputKeys.Text}");
        }

        return plan.Violations.Count > failures ? null : new(title!, text!);
    }

    // Invalid fields read as absent; their violations already fail the plan, so the spec is never applied.
    private static ChildSpec? ParseChild(JsonElement entry, string target, ItemTypeDefinition childType, IReadOnlyList<string> allowed, Plan plan)
    {
        if (!IsObject(entry, target, allowed, plan))
        {
            return null;
        }

        var id = Field(entry, OutputKeys.Id, target, plan, v => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()), v => new WorkItemId(v.GetString()!));
        var title = Field(entry, OutputKeys.Title, target, plan, v => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()), v => v.GetString()!);
        var links = plan.Def.Links
            .Select(l => (Kind: new RelationKind(l.Name), Ids: Field(entry, l.Name, target, plan, v => Ids(v) is not null, v => Ids(v)!)))
            .Where(l => l.Ids is not null)
            .Select(l => new KeyValuePair<RelationKind, IReadOnlyList<WorkItemId>>(l.Kind, l.Ids!))
            .ToList();
        var sections = Field(entry, OutputKeys.Sections, target, plan, IsSectionMap, v => v.EnumerateObject()
            .Select(p => new KeyValuePair<SectionName, string>(new SectionName(p.Name), p.Value.GetString()!))
            .ToList());
        var scope = Field(entry, OutputKeys.Scope, target, plan, v => childType.HasFileScope && Globs(v) is { } globs && FileScope.Create(globs) is Outcome<FileScope>.Ok,
            v => new FileScope(Globs(v)!));

        return new(id, title, scope, links, sections);
    }

    // Absent → default; present but invalid → schema-invalid at <target>.<name>.
    private static T? Field<T>(JsonElement entry, string name, string target, Plan plan, Func<JsonElement, bool> valid, Func<JsonElement, T> read)
        where T : class
    {
        if (!entry.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null)
        {
            return null;
        }

        if (valid(value))
        {
            return read(value);
        }

        plan.Fail($"Field '{name}' is invalid for this entry.", $"{target}.{name}");
        return null;
    }

    // Unknown fields are reported but don't stop the entry's other checks, so every reason surfaces at once.
    private static bool IsObject(JsonElement entry, string target, IReadOnlyList<string> allowed, Plan plan)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            plan.Fail("Entry must be a JSON object.", target);
            return false;
        }

        foreach (var name in entry.EnumerateObject().Select(p => p.Name).Where(n => !allowed.Contains(n)))
        {
            plan.Fail($"Field '{name}' is not one of [{string.Join(", ", allowed)}].", $"{target}.{name}");
        }

        return true;
    }

    private static JsonElement? Part(StageOutput output, string name, bool declared, JsonValueKind kind, Plan plan)
    {
        if (!output.TryGet(name, out var value))
        {
            return null;
        }

        if (!declared)
        {
            plan.Fail($"Stage output part '{name}' is not declared for this action.", name);
            return null;
        }

        if (value.ValueKind != kind)
        {
            plan.Fail($"Stage output part '{name}' must be a JSON {kind}.", name);
            return null;
        }

        return value;
    }

    private static bool IsSectionMap(JsonElement map) =>
        map.ValueKind == JsonValueKind.Object
        && map.EnumerateObject().All(p => !string.IsNullOrWhiteSpace(p.Name) && p.Value.ValueKind == JsonValueKind.String);

    private static string? NonBlank(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static List<string>? Globs(JsonElement list) =>
        list.ValueKind == JsonValueKind.Array && list.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String)
            ? list.EnumerateArray().Select(e => e.GetString()!).ToList()
            : null;

    private static List<WorkItemId>? Ids(JsonElement list) =>
        Globs(list) is { } texts && texts.All(t => !string.IsNullOrWhiteSpace(t)) ? texts.Select(t => new WorkItemId(t)).ToList() : null;

    private sealed record ChildSpec(
        WorkItemId? Id,
        string? Title,
        FileScope? Scope,
        IReadOnlyList<KeyValuePair<RelationKind, IReadOnlyList<WorkItemId>>> Links,
        IReadOnlyList<KeyValuePair<SectionName, string>>? Sections);

    private sealed class Plan(WorkflowDefinition def, TransitionDefinition transition, ItemContext ctx, OperationId op)
    {
        public WorkflowDefinition Def => def;

        // Link keys are the catalog's names, so a child entry can carry any declared relation.
        public IReadOnlyList<string> ChildKeys { get; } =
            [OutputKeys.Id, OutputKeys.Title, OutputKeys.Scope, .. def.Links.Select(l => l.Name), OutputKeys.Sections];

        public TransitionDefinition Transition => transition;

        public ItemContext Ctx => ctx;

        public WorkItem Item => ctx.Item;

        public OperationId Op => op;

        public List<Violation> Violations { get; } = [];

        public List<Action> Commands { get; } = [];

        public List<ChildDraft> Drafts { get; } = [];

        public List<WorkItem> Updated { get; } = [];

        public List<PlannedLink> Links { get; } = [];

        public void Link(string path, RelationKind kind, IEnumerable<WorkItemId>? targets, ItemTypeName sourceType, WorkItemId? source) =>
            Links.AddRange((targets ?? []).Select(t => new PlannedLink(path, kind, t, sourceType, source)));

        // Output child and finding types are validated at load, so they always resolve.
        public ItemTypeDefinition TypeOf(ItemTypeName type) =>
            ((Outcome<ItemTypeDefinition>.Ok)def.TypeOf(type)).Value;

        public void Fail(string message, string target) => Violations.Add(new(ViolationCode.SchemaInvalid, message, target));
    }
}
