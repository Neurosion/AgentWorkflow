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
        DateTimeOffset now,
        HierarchyOptions? hierarchy = null)
    {
        var typeOf = def.TypeOf(ctx.Item.Type);
        if (typeOf is not Outcome<ItemTypeDefinition>.Ok { Value: var type })
        {
            return Outcome.Fail<SubmitPlan>(((Outcome<ItemTypeDefinition>.Failed)typeOf).Violations);
        }

        var plan = new Plan(def, transition, ctx, op) { Limits = hierarchy ?? HierarchyOptions.Default };
        UnknownKeys(transition, output, plan);
        Resolves(transition, ctx.Item, output, now, plan);
        SectionFields(transition, output, plan);
        ActivityEntries(transition, output, actor, now, plan);
        RelationEntries(transition, output, plan);
        ChildEntries(output, plan);
        ItemEntries(output, plan);
        Review(transition, output, actor, now, plan);

        if (plan.Violations.Count > 0)
        {
            return Outcome.Fail<SubmitPlan>(plan.Violations);
        }

        plan.Commands.ForEach(command => command());
        return Outcome.Ok(new SubmitPlan(ctx.Item, plan.Drafts, plan.Updated) { Links = plan.Links, WrittenSections = plan.Written });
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
            known.UnionWith([OutputKeys.Activities, OutputKeys.Relations, OutputKeys.Children, OutputKeys.Items]);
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
            plan.Written.Add(section);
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
            var ids = LiteralIds(property.Value);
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

    private sealed record Entry(string Target, string? Key, ItemTypeDefinition? Type, string? Parent, ChildSpec Spec);

    private static void ItemEntries(StageOutput output, Plan plan)
    {
        if (Part(output, OutputKeys.Items, plan.Transition.Output.Children.Count > 0, JsonValueKind.Array, plan) is not { } list)
        {
            return;
        }

        if (list.GetArrayLength() > plan.Limits.MaxItems)
        {
            plan.Fail($"Field '{OutputKeys.Items}' holds {list.GetArrayLength()} entries; at most {plan.Limits.MaxItems} are allowed.", OutputKeys.Items);
            return;
        }

        var entries = list.EnumerateArray()
            .Select((element, i) => ParseEntry(element, $"{OutputKeys.Items}[{i}]", plan))
            .OfType<Entry>()
            .ToList();
        var keyed = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(e => e.Key is not null))
        {
            if (!keyed.TryAdd(entry.Key!, entry))
            {
                plan.CurrentKey = entry.Key;
                plan.Fail($"Key '{entry.Key}' is used by more than one entry.", $"{entry.Target}.{OutputKeys.Key}");
                plan.CurrentKey = null;
            }
        }

        foreach (var entry in entries)
        {
            plan.CurrentKey = entry.Key;
            ApplyEntry(entry, keyed, plan);
        }

        plan.CurrentKey = null;
        ParentCycles(keyed, plan);
        OwnSectionMarkers(output, keyed, plan);
    }

    // Reads one entry's shape; what depends on the other entries (keys, parents) waits until all are read.
    private static Entry? ParseEntry(JsonElement element, string target, Plan plan)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            plan.Fail("Entry must be a JSON object.", target);
            return null;
        }

        var key = NonBlank(element, OutputKeys.Key);
        if (element.TryGetProperty(OutputKeys.Key, out _) && !EntryKeys.IsValid(key))
        {
            plan.Fail($"Field '{OutputKeys.Key}' must be 1-64 letters, digits, '_' or '-', starting with a letter.", $"{target}.{OutputKeys.Key}");
            key = null;
        }

        plan.CurrentKey = key;
        try
        {
            var childType = EntryType(element, target, plan);
            string[] allowed = [OutputKeys.Key, OutputKeys.Type, OutputKeys.Parent, .. plan.ChildKeys];
            if (!IsObject(element, target, allowed, plan))
            {
                return null;
            }

            var id = Field(element, OutputKeys.Id, target, plan, IsNonBlankString, v => new WorkItemId(v.GetString()!));
            var parent = Field(element, OutputKeys.Parent, target, plan, IsNonBlankString, v => v.GetString()!);
            var title = Field(element, OutputKeys.Title, target, plan, IsNonBlankString, v => v.GetString()!);
            var links = plan.Def.Links
                .Select(l => (Kind: new RelationKind(l.Name), Ids: Field(element, l.Name, target, plan, v => RefIds(v) is not null, v => RefIds(v)!)))
                .Where(l => l.Ids is not null)
                .Select(l => new KeyValuePair<RelationKind, IReadOnlyList<WorkItemId>>(l.Kind, l.Ids!))
                .ToList();
            var sections = Field(element, OutputKeys.Sections, target, plan, IsSectionMap, v => v.EnumerateObject()
                .Select(p => new KeyValuePair<SectionName, string>(new SectionName(p.Name), p.Value.GetString()!))
                .ToList());
            var scope = Field(element, OutputKeys.Scope, target, plan,
                v => childType is null || childType.HasFileScope && Globs(v) is { } globs && FileScope.Create(globs) is Outcome<FileScope>.Ok,
                v => new FileScope(Globs(v)!));

            return new(target, key, childType, parent, new(id, title, scope, links, sections));
        }
        finally
        {
            plan.CurrentKey = null;
        }
    }

    private static ItemTypeDefinition? EntryType(JsonElement element, string target, Plan plan)
    {
        var path = $"{target}.{OutputKeys.Type}";
        if (NonBlank(element, OutputKeys.Type) is not { } name)
        {
            plan.Fail($"Entry needs a '{OutputKeys.Type}'.", path);
            return null;
        }

        var type = new ItemTypeName(name);
        if (plan.Def.TypeOf(type) is not Outcome<ItemTypeDefinition>.Ok { Value: var defined })
        {
            plan.Fail($"Type '{name}' is not defined by this workflow.", path);
            return null;
        }

        if (!plan.Transition.Output.Children.Contains(type))
        {
            plan.Fail($"Type '{name}' is not one of [{string.Join(", ", plan.Transition.Output.Children)}] for '{plan.Transition.Trigger}' from '{plan.Transition.From}'.", path);
            return null;
        }

        return defined;
    }

    private static void ApplyEntry(Entry entry, Dictionary<string, Entry> keyed, Plan plan)
    {
        var (target, key, type, _, spec) = entry;
        if (key is not null && spec.Id is not null)
        {
            plan.Fail($"An entry has either '{OutputKeys.Key}' (creates) or '{OutputKeys.Id}' (revises), not both.", target);
            return;
        }

        if (type is null)
        {
            return;
        }

        var revised = spec.Id is { } id
            ? plan.Ctx.Children.FirstOrDefault(c => c.Id == id && c.Parent == plan.Item.Id)
            : null;
        if (spec.Id is { } missing && revised is null)
        {
            plan.Violations.Add(new(ViolationCode.NotFound, $"'{missing}' is not a child of '{plan.Item.Id}'.", $"{target}.{OutputKeys.Id}"));
            return;
        }

        var failures = plan.Violations.Count;
        var parent = revised is null ? ParentOf(entry, type, keyed, plan) : RevisedParent(entry, plan);
        ReferencedKeys(entry, revised is not null, keyed, plan);
        if (plan.Violations.Count > failures)
        {
            return;
        }

        if (revised is not null)
        {
            Update(revised, type, spec, target, plan);
        }
        else
        {
            New(type, spec, target, plan, parent, key);
        }
    }

    // The submitting item or a key. A foreign existing parent is refused: ids reserve on, and the commit
    // marker lives on, the submitting item, so such a child would never read as committed.
    private static WorkItemId? ParentOf(Entry entry, ItemTypeDefinition type, Dictionary<string, Entry> keyed, Plan plan)
    {
        var path = $"{entry.Target}.{OutputKeys.Parent}";
        if (entry.Parent is null || entry.Parent == plan.Item.Id.Value)
        {
            return plan.Item.Id;
        }

        if (!EntryKeys.IsRef(entry.Parent))
        {
            plan.Fail($"Parent '{entry.Parent}' must be the submitting item '{plan.Item.Id}' or a key; a child of another existing item cannot be created here.", path);
            return null;
        }

        if (EntryKeys.ParseRef(entry.Parent, path) is Outcome<string>.Failed bad)
        {
            plan.Fail(bad.Violations[0].Message, path);
            return null;
        }

        var parentKey = entry.Parent[1..];
        if (!keyed.TryGetValue(parentKey, out var parent))
        {
            plan.Fail($"Parent names key '{parentKey}', which no entry has.", path);
            return null;
        }

        if (parent.Type is { } parentType && !plan.Def.IsAllowedChild(parentType.Name, type.Name))
        {
            plan.Fail($"'{type.Name}' is not an allowed child of '{parentType.Name}' (entry '{parentKey}').", path);
            return null;
        }

        return EntryKeys.Placeholder(parentKey);
    }

    private static WorkItemId? RevisedParent(Entry entry, Plan plan)
    {
        if (entry.Parent is not null && entry.Parent != plan.Item.Id.Value)
        {
            plan.Fail($"A revised entry cannot move to parent '{entry.Parent}'.", $"{entry.Target}.{OutputKeys.Parent}");
        }

        return null;
    }

    // Keys in links and markers in text must name an entry of this list. Revisions apply before ids exist,
    // so they cannot carry either.
    private static void ReferencedKeys(Entry entry, bool revised, Dictionary<string, Entry> keyed, Plan plan)
    {
        foreach (var (kind, ids) in entry.Spec.Links)
        {
            foreach (var id in ids.Where(EntryKeys.IsPlaceholder))
            {
                var path = $"{entry.Target}.{kind}";
                if (revised)
                {
                    plan.Fail($"A revised entry cannot link to key '{id.Value[1..]}'.", path);
                }
                else if (!keyed.ContainsKey(id.Value[1..]))
                {
                    plan.Fail($"Link '{kind}' names key '{id.Value[1..]}', which no entry has.", path);
                }
            }
        }

        var texts = new List<(string Path, string Text)>();
        if (entry.Spec.Title is { } title)
        {
            texts.Add(($"{entry.Target}.{OutputKeys.Title}", title));
        }

        texts.AddRange((entry.Spec.Sections ?? []).Select(s => ($"{entry.Target}.{OutputKeys.Sections}.{s.Key}", s.Value)));
        foreach (var (path, text) in texts)
        {
            foreach (var marker in TextMarkers.KeysIn(text))
            {
                if (revised)
                {
                    plan.Fail($"A revised entry cannot use the marker '{{@{marker}}}'.", path);
                }
                else if (!keyed.ContainsKey(marker))
                {
                    plan.Fail($"Marker '{{@{marker}}}' names a key no entry has.", path);
                }
            }
        }
    }

    private static void OwnSectionMarkers(StageOutput output, Dictionary<string, Entry> keyed, Plan plan)
    {
        foreach (var field in plan.Transition.Output.Sections.Keys)
        {
            if (!output.TryGet(field, out var value) || value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            foreach (var marker in TextMarkers.KeysIn(value.GetString()!).Where(m => !keyed.ContainsKey(m)))
            {
                plan.Fail($"Marker '{{@{marker}}}' names a key no entry has.", field);
            }
        }
    }

    private static void ParentCycles(Dictionary<string, Entry> keyed, Plan plan)
    {
        var parentOf = keyed.Values
            .Where(e => e.Parent is not null && EntryKeys.IsRef(e.Parent) && keyed.ContainsKey(e.Parent[1..]))
            .ToDictionary(e => e.Key!, e => e.Parent![1..]);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var tooDeep = false;
        foreach (var start in parentOf.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var chain = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var at = start;
            while (parentOf.TryGetValue(at, out var up) && seen.Add(at))
            {
                chain.Add(at);
                at = up;
            }

            if (seen.Contains(at) && !reported.Contains(at))
            {
                reported.UnionWith(chain.SkipWhile(k => k != at));
                plan.CurrentKey = start;
                plan.Fail($"Parents form a cycle: {string.Join(" -> ", chain.SkipWhile(k => k != at))} -> {at}.", $"{keyed[start].Target}.{OutputKeys.Parent}");
                plan.CurrentKey = null;
            }
            else if (!tooDeep && chain.Count + 1 > plan.Limits.MaxDepth && !seen.Contains(at))
            {
                tooDeep = true;
                plan.CurrentKey = start;
                plan.Fail($"Entries nest {chain.Count + 1} deep; at most {plan.Limits.MaxDepth} levels are allowed.", $"{keyed[start].Target}.{OutputKeys.Parent}");
                plan.CurrentKey = null;
            }
        }
    }

    private static bool IsNonBlankString(JsonElement v) => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString());

    // "@key" becomes the key's placeholder id; anything else is an existing id.
    private static List<WorkItemId>? RefIds(JsonElement list)
    {
        if (Ids(list) is not { } ids || ids.Any(i => EntryKeys.IsRef(i.Value) && !EntryKeys.IsValid(i.Value[1..])))
        {
            return null;
        }

        return ids.Select(i => EntryKeys.IsRef(i.Value) ? EntryKeys.Placeholder(i.Value[1..]) : i).ToList();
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

    private static void New(ItemTypeDefinition childType, ChildSpec spec, string target, Plan plan, WorkItemId? parent = null, string? key = null)
    {
        if (spec.Title is not { } title)
        {
            plan.Fail($"A new child needs a '{OutputKeys.Title}'.", $"{target}.{OutputKeys.Title}");
            return;
        }

        foreach (var (kind, ids) in spec.Links)
        {
            plan.Link($"{target}.{kind}", kind, ids, childType.Name, key is null ? null : EntryKeys.Placeholder(key));
        }

        plan.Drafts.Add(new(
            childType.Name, title, childType.Initial, parent ?? plan.Item.Id, new(plan.Op, plan.Transition.From),
            spec.Scope ?? FileScope.Empty, spec.Links.SelectMany(l => l.Value.Select(t => new Relation(l.Key, t))), spec.Sections ?? [], key));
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
            .Select(l => (Kind: new RelationKind(l.Name), Ids: Field(entry, l.Name, target, plan, v => LiteralIds(v) is not null, v => LiteralIds(v)!)))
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

    // Only `items[]` entries may name keys; elsewhere a "@key" would be stored as a literal id.
    private static List<WorkItemId>? LiteralIds(JsonElement list) =>
        Ids(list) is { } ids && !ids.Any(EntryKeys.IsPlaceholder) ? ids : null;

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
        public HierarchyOptions Limits { get; init; } = HierarchyOptions.Default;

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

        public List<SectionName> Written { get; } = [];

        // Names the entry in every violation raised while it is being read.
        public string? CurrentKey { get; set; }

        public void Link(string path, RelationKind kind, IEnumerable<WorkItemId>? targets, ItemTypeName sourceType, WorkItemId? source) =>
            Links.AddRange((targets ?? []).Select(t => new PlannedLink(path, kind, t, sourceType, source)));

        // Output child and finding types are validated at load, so they always resolve.
        public ItemTypeDefinition TypeOf(ItemTypeName type) =>
            ((Outcome<ItemTypeDefinition>.Ok)def.TypeOf(type)).Value;

        public void Fail(string message, string target) =>
            Violations.Add(new(ViolationCode.SchemaInvalid, CurrentKey is null ? message : $"Entry '{CurrentKey}': {message}", target));
    }
}
