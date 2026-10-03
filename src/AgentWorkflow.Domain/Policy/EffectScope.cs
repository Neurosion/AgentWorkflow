using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// What a transition's effects see and may target. Item is as planned (after its own transition and output);
// the rest as read, committed only. TargetContexts give a target's own children for its gates (none if absent).
public sealed record EffectScope
{
    public const string ItemRoot = "item";
    public const string TargetRoot = "target";
    public const string ParentRoot = "parent";
    public const string ChildrenRoot = "children";
    public const string SiblingsRoot = "siblings";
    public const string OutputRoot = "output";

    public EffectScope(
        WorkItem item,
        WorkItem? parent,
        IEnumerable<WorkItem> children,
        IEnumerable<WorkItem> siblings,
        StageOutput output,
        IReadOnlyDictionary<WorkItemId, ItemContext>? targetContexts = null,
        IReadOnlyDictionary<RelationKind, IReadOnlyList<WorkItem>>? relatedBy = null)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        Parent = parent;
        Children = ValueList<WorkItem>.From(children.Where(c => c.Parent == item.Id));
        Siblings = ValueList<WorkItem>.From(siblings.Where(s => parent is not null && s.Parent == parent.Id && s.Id != item.Id));
        Output = output ?? throw new ArgumentNullException(nameof(output));
        TargetContexts = targetContexts ?? new Dictionary<WorkItemId, ItemContext>();
        RelatedBy = relatedBy ?? new Dictionary<RelationKind, IReadOnlyList<WorkItem>>();
    }

    // Roots an expression may read; adapters check `var` paths against them at load.
    public static IReadOnlyList<string> Roots { get; } = [ItemRoot, TargetRoot, ParentRoot, ChildrenRoot, SiblingsRoot, OutputRoot];

    public WorkItem Item { get; }

    public WorkItem? Parent { get; }

    public IReadOnlyList<WorkItem> Children { get; }

    public IReadOnlyList<WorkItem> Siblings { get; }

    public StageOutput Output { get; }

    public IReadOnlyDictionary<WorkItemId, ItemContext> TargetContexts { get; }

    // Items each relation of Item points at, as read; only relations an effect follows need an entry.
    public IReadOnlyDictionary<RelationKind, IReadOnlyList<WorkItem>> RelatedBy { get; }

    // Siblings are the parent's other committed children.
    public static EffectScope Of(ItemContext ctx, IEnumerable<WorkItem> parentChildren, StageOutput output) =>
        new(
            ctx.Item,
            ctx.Parent,
            ctx.CommittedChildren,
            ctx.Parent is { } parent ? parentChildren.Where(c => ItemContext.IsCommitted(c, parent)) : [],
            output);

    // Write order: children, siblings, parent, then relation targets; the item itself is written last by the caller.
    public IEnumerable<WorkItem> Related =>
        new List<WorkItem>([.. Children, .. Siblings, .. Parent is { } p ? [p] : Array.Empty<WorkItem>(), .. RelatedBy.Values.SelectMany(v => v)])
            .DistinctBy(i => i.Id);

    public IEnumerable<WorkItem> Resolve(EffectDefinition effect) =>
        effect.Target == EffectTarget.Related
            ? effect.Relation is { } relation && RelatedBy.TryGetValue(relation, out var items) ? items : []
            : Resolve(effect.Target);

    public IEnumerable<WorkItem> Resolve(EffectTarget target)
    {
        if (target == EffectTarget.Self)
        {
            return [Item];
        }

        if (target == EffectTarget.Children)
        {
            return Children;
        }

        if (target == EffectTarget.Siblings)
        {
            return Siblings;
        }

        return target == EffectTarget.Parent && Parent is { } parent ? [parent] : [];
    }

    public ItemContext ContextOf(WorkItem target) => TargetContexts.GetValueOrDefault(target.Id) ?? new ItemContext(target);

    // Fresh nodes per call: a JsonNode has one parent, and expressions must not see each other's results.
    public JsonObject Data(WorkItem target) => new()
    {
        [ItemRoot] = Project(Item),
        [TargetRoot] = Project(target),
        [ParentRoot] = Parent is { } p ? Project(p) : null,
        [ChildrenRoot] = new JsonArray([.. Children.Select(Project)]),
        [SiblingsRoot] = new JsonArray([.. Siblings.Select(Project)]),
        [OutputRoot] = JsonNode.Parse(Output.Root.GetRawText()),
    };

    // Custom fields sit beside the built-ins; their names can't collide (FieldDefinition.Reserved).
    private static JsonNode Project(WorkItem i)
    {
        var projected = new JsonObject
        {
            [ItemField.Id.Value] = i.Id.Value,
            [ItemField.Type.Value] = i.Type.Value,
            [ItemField.Status.Value] = i.State.Value,
            [ItemField.Assignee.Value] = i.Assignee?.Value,
            [ItemField.Priority.Value] = i.Priority,
            [ItemField.Parent.Value] = i.Parent?.Value,
        };
        foreach (var (name, value) in i.Fields)
        {
            projected[name] = value.ToJson();
        }

        return projected;
    }
}
