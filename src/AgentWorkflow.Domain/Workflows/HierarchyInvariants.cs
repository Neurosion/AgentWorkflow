using AgentWorkflow.Domain.Primitives;
using static AgentWorkflow.Domain.Workflows.Invalid;

namespace AgentWorkflow.Domain.Workflows;

// Parent→child pairs, id suffixes, and every stage reference that crosses into another type.
internal sealed class HierarchyInvariants(
    DefinitionScope scope,
    IReadOnlyList<ChildRule> declaredRules,
    ItemTypeName? flagType,
    ItemTypeName? findingType)
{
    public IEnumerable<Violation> Check() =>
    [
        .. SpecialTypes(),
        .. ChildRules(),
        .. FlagEverywhere(),
        .. Suffixes(),
        .. scope.Types.SelectMany(t => t.Stages.SelectMany(s => Stage(t, s))),
        .. scope.Types.Where(t => t.Stages.Count == 0).SelectMany(t => t.Transitions.SelectMany(tr => Action(t, tr))),
    ];

    private IEnumerable<Violation> SpecialTypes()
    {
        if (flagType is null)
        {
            yield return Rejected("No flag type is declared.", null);
        }
        else if (scope.Find(flagType) is null)
        {
            yield return Type(flagType, "Flag type");
        }

        if (findingType is not null && scope.Find(findingType) is null)
        {
            yield return Type(findingType, "Finding type");
        }
    }

    private IEnumerable<Violation> ChildRules() =>
        declaredRules.SelectMany(r =>
            (r.Parent == ChildRule.AnyParent ? [] : scope.Declared(r.Parent, "Child rule parent"))
            .Concat(scope.Declared(r.Child, "Child rule child")));

    // raise_flag must work on any item, flags included.
    private IEnumerable<Violation> FlagEverywhere() =>
        scope.Find(flagType) is null
            ? []
            : scope.Types.DistinctBy(t => t.Name).SelectMany(t => scope.Allowed(t.Name, flagType!, "Flag type"));

    // Child ids are <parent>-<suffix><n>: letters-only keeps the split unambiguous; case-insensitive
    // uniqueness keeps ids distinct on case-insensitive stores.
    private IEnumerable<Violation> Suffixes()
    {
        var types = scope.Types.DistinctBy(t => t.Name).ToList();
        foreach (var t in types.Where(t => !string.IsNullOrWhiteSpace(t.IdSuffix) && !t.IdSuffix.All(char.IsAsciiLetter)))
        {
            yield return Rejected($"Id-suffix '{t.IdSuffix}' of type '{t.Name}' must be letters only (A-Z, a-z).", t.IdSuffix);
        }

        var children = types.Where(t => scope.CanBeChild(t.Name)).ToList();
        foreach (var t in children.Where(t => string.IsNullOrWhiteSpace(t.IdSuffix)))
        {
            yield return Rejected($"Type '{t.Name}' can be a child but declares no id-suffix.", t.Name.Value);
        }

        var suffixed = children.Where(t => !string.IsNullOrWhiteSpace(t.IdSuffix));
        foreach (var dup in suffixed.GroupBy(t => t.IdSuffix, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            yield return Rejected($"Id-suffix '{dup.Key}' is used by types {string.Join(", ", dup.Select(t => $"'{t.Name}'"))}.", dup.Key);
        }
    }

    private IEnumerable<Violation> Stage(ItemTypeDefinition type, StageDefinition stage)
    {
        var what = $"Stage '{stage.State}' of type '{type.Name}'";
        foreach (var child in stage.Output.Children)
        {
            foreach (var v in scope.Declared(child, $"{what} output child").Concat(scope.Allowed(type.Name, child, $"{what} output")))
            {
                yield return v;
            }
        }

        foreach (var v in Review(type, stage, what))
        {
            yield return v;
        }

        var parents = scope.ParentsOf(type.Name).ToList();
        foreach (var state in stage.ParentStates.Where(s => !parents.Any(p => p.IsDeclared(s))))
        {
            yield return new(
                ViolationCode.UndeclaredState,
                $"{what} parent state '{state}' is not a state of any allowed parent type.",
                state.Value);
        }
    }

    private IEnumerable<Violation> Action(ItemTypeDefinition type, TransitionDefinition action)
    {
        var what = $"Action '{action.Trigger}' from '{action.From}' of type '{type.Name}'";
        foreach (var child in action.Output.Children)
        {
            foreach (var v in scope.Declared(child, $"{what} output child").Concat(scope.Allowed(type.Name, child, $"{what} output")))
            {
                yield return v;
            }
        }

        foreach (var v in Review(type, action.Review, action.From, what))
        {
            yield return v;
        }
    }

    private IEnumerable<Violation> Review(ItemTypeDefinition type, StageDefinition stage, string what) =>
        Review(type, stage.Review, stage.State, what);

    private IEnumerable<Violation> Review(ItemTypeDefinition type, ReviewSettings? review, StateName state, string what)
    {
        switch (review?.Feedback)
        {
            case FeedbackMode.ChildItems items:
                return scope.Declared(items.FindingType, $"{what} finding type")
                    .Concat(scope.Allowed(type.Name, items.FindingType, $"{what} review"));
            case null when review is not null && findingType is null:
                return [Rejected($"{what} review has no feedback mode and no finding type is declared.", state.Value)];
            case null when review is not null:
                return scope.Allowed(type.Name, findingType!, $"{what} review");
            default:
                return [];
        }
    }
}
