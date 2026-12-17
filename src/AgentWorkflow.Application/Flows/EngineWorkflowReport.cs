using System.Text.Json;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Application.Flows;

// get_workflow over the engine: the loaded definition described from its actions and stage contexts. The outline and index carry
// every state, claim and move; the full view adds guards, gates, advances and derived rules. A gate is the children guard on a move into
// a state; an advance is a `child-settled` move; children are the types a move files (`output.items`); the finding type is the one a
// review files its findings as.
public sealed class EngineWorkflowReport(
    string workflowId,
    IReadOnlyList<ActionDefinition> actions,
    IReadOnlyDictionary<string, string> initials,
    IReadOnlyDictionary<string, IReadOnlyList<string>> terminal,
    DefinitionReads reads,
    IReadOnlyList<CreateOffer> creates,
    IReadOnlyDictionary<string, RootIdRule>? rootIds = null,
    IReadOnlyDictionary<string, IReadOnlyList<DerivedRule>>? derived = null)
{
    private const string Everyone = "everyone";
    private const string System = "system";

    private const string IndexDetail =
        "Types only. get_workflow(type) outlines one type's states, claims and moves; get_workflow(view=full) adds guards, effects, gates, advances and derived rules. "
        + "get_item(item) gives the schema, required fields and requires for that item's next moves.";

    private const string OutlineDetail =
        "Outline only; a move listing several `from` states, or roles [\"everyone\"], is one row for all of them. "
        + "get_item(item) gives the schema, required fields and requires for that item's next moves; "
        + "get_workflow(type, view=full) gives guards, effects, gates, advances and derived rules.";

    private const string ViewOutline = "outline";
    private const string ViewFull = "full";
    private const string ViewDiagram = "diagram";
    private const string ViewCreates = "creates";

    private readonly HashSet<string> roles = [.. actions.SelectMany(a => a.Roles).Where(r => r != System)];

    public Outcome<object> Run(string? type, string? view, string role)
    {
        switch (view ?? ViewOutline)
        {
            case ViewCreates:
                return Outcome.Ok<object>(Offers(role));
            case var v when v is ViewOutline or ViewFull or ViewDiagram:
                // Definition readers are the roles that hold no claim.
                if (actions.Any(a => a.Roles.Contains(role) && Claims(a)))
                    return Outcome.Fail<object>(new Violation(ViolationCode.RoleDenied, $"Role '{role}' may not read the workflow definition.", role));
                var types = type is null ? [.. reads.Stages.Keys] : reads.Stages.ContainsKey(type) ? new List<string> { type } : [];
                if (types.Count == 0)
                    return Outcome.Fail<object>(new Violation(ViolationCode.NotFound, $"Type '{type}' is not declared.", type));
                return Outcome.Ok(v switch
                {
                    ViewDiagram => new WorkflowDiagramsView(workflowId, [.. types.Select(t => new DiagramView(t, Mermaid(t)))]),
                    ViewFull => new WorkflowView(workflowId, FindingType(), [.. types.Select(Describe)]),
                    _ when type is null => new WorkflowIndexView(workflowId, FindingType(), IndexDetail, [.. types.Select(Index)]),
                    _ => (object)new WorkflowOutlineView(workflowId, FindingType(), OutlineDetail, [.. types.Select(Outline)]),
                });
            default:
                return Outcome.Fail<object>(new Violation(
                    ViolationCode.Rejected,
                    $"Unknown view '{view}'; use {ViewOutline}, {ViewFull}, {ViewDiagram} or {ViewCreates}.",
                    view));
        }
    }

    // What the role may create: the type names the offer; the schema is the one the create action validates.
    private IReadOnlyList<CreateOfferView> Offers(string role) =>
        [.. creates.Where(c => c.Roles.Contains(role)).Select(c => new CreateOfferView(
            c.Type,
            c.Requires?.Schema is { } schema ? JsonSerializer.SerializeToElement(schema) : null,
            c.Requires?.Binds ?? []))];

    private static bool Claims(ActionDefinition a) => a.Do?.Any(c => c.Name == "lease-take") == true;

    private IEnumerable<ActionDefinition> Of(string type) => actions.Where(a => a.Type is null || a.Type == type);

    private static string Trigger(ActionDefinition a) => a.On.Data?.GetValueOrDefault("trigger") as string ?? a.On.Name;

    private static string? TargetOf(ActionDefinition a) =>
        a.Do?.FirstOrDefault(c => c.Name == "transition")?.Inputs?.GetValueOrDefault("to") as string;

    private IReadOnlyList<StateView> States(string type) =>
        [.. reads.Stages[type].Keys.Select(s => new StateView(s, terminal.GetValueOrDefault(type)?.Contains(s) == true ? "terminal" : "normal", []))];

    private string? Prefix(string type) => rootIds?.GetValueOrDefault(type)?.Prefix;

    private bool FileScope(string type) => reads.FileScopeTypes?.Contains(type) == true;

    private TypeIndexView Index(string type) => new(type, Prefix(type), initials.GetValueOrDefault(type, ""), FileScope(type), [.. reads.Stages[type].Keys]);

    private TypeOutlineView Outline(string type) => new(
        type,
        Prefix(type),
        initials.GetValueOrDefault(type, ""),
        FileScope(type),
        [.. States(type).Select(s => new StateOutlineView(s.Name, s.Kind))],
        [.. Claim(type).Select(c => new ClaimOutlineView(c.State, c.Roles, c.Projection, c.ParentProjection))],
        Moves(type, full: false));

    private TypeView Describe(string type) => new(
        type, Prefix(type), initials.GetValueOrDefault(type, ""), FileScope(type), States(type), Moves(type, full: true), Claim(type),
        Gates(type), Advances(type), Derived(type), Children(type));

    private static readonly string[] ChildGuards = ["children-all-in", "children-any-in", "children-none-in"];

    private static bool Settles(ActionDefinition a) => a.On.Name == WorkflowEvents.ChildSettled;

    private static CommandCall? ChildGuard(ActionDefinition a) => a.If?.FirstOrDefault(g => ChildGuards.Contains(g.Name));

    private static string Quantifier(string guard) => guard["children-".Length..guard.LastIndexOf("-in", StringComparison.Ordinal)];

    private static IReadOnlyList<string> Names(object? value) => value switch
    {
        null => [],
        string text => [.. text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)],
        IEnumerable<object?> many => [.. many.Select(v => v?.ToString() ?? "").Where(v => v.Length > 0)],
        _ => [value.ToString() ?? ""],
    };

    private static int Min(CommandCall guard) =>
        int.TryParse(guard.Inputs?.GetValueOrDefault("min")?.ToString(), out var min) ? min : guard.Name == "children-all-in" ? 1 : 0;

    // The children guard on each move into a state.
    private IReadOnlyList<GateView> Gates(string type) =>
        [.. Of(type).Where(a => !Settles(a) && TargetOf(a) is not null && ChildGuard(a) is not null).Select(a =>
        {
            var g = ChildGuard(a)!;
            return new GateView([TargetOf(a)!], Names(g.Inputs?.GetValueOrDefault("types")), Quantifier(g.Name), new SelectorView(null, Names(g.Inputs?.GetValueOrDefault("states"))), Min(g));
        })];

    // The moves a child settling fires on this type.
    private IReadOnlyList<AdvanceView> Advances(string type) =>
        [.. Of(type).Where(Settles).Select(a =>
        {
            var g = ChildGuard(a);
            return new AdvanceView(
                string.Join(", ", Names(g?.Inputs?.GetValueOrDefault("types"))),
                new SelectorView(null, Names(g?.Inputs?.GetValueOrDefault("states"))),
                a.Name);
        })];

    private IReadOnlyList<DerivedView> Derived(string type) =>
        [.. (derived?.GetValueOrDefault(type) ?? []).Select(d => new DerivedView(
            d.Name, d.State,
            [.. d.When.OfType<DerivedChildren>().Select(c => $"{c.Op} children{(c.Types.Count > 0 ? $" of {string.Join(", ", c.Types)}" : "")} in [{string.Join(", ", c.States)}]{(c.Min > 0 ? $" min {c.Min}" : "")}")]))];

    private IReadOnlyList<string> Children(string type) =>
        [.. Of(type).SelectMany(a => a.Do ?? []).Where(c => c.Name == "file-children").SelectMany(c => Names(c.Inputs?.GetValueOrDefault("types"))).Distinct()];

    // The type a review files its findings as, when the definition has one.
    private string? FindingType() =>
        actions.SelectMany(a => a.Do ?? []).Where(c => c.Name == "record-review" && c.Inputs?.GetValueOrDefault("mode") as string == "child-items")
            .Select(c => c.Inputs?.GetValueOrDefault("type") as string).FirstOrDefault(t => t is not null);

    private IReadOnlyList<ClaimReportView> Claim(string type) =>
        [.. Of(type).Where(Claims).Select(a =>
        {
            var context = reads.Stages[type].GetValueOrDefault(a.From)?.For(a.Roles.FirstOrDefault() ?? "");
            return new ClaimReportView(
                a.From,
                TargetOf(a) ?? a.From,
                a.Roles,
                a.Do!.First(c => c.Name == "lease-take").Inputs?.GetValueOrDefault("duration")?.ToString() ?? "",
                context?.Parts ?? [],
                context?.Parent ?? [],
                Guards(a));
        })];

    private static IReadOnlyList<GuardView> Guards(ActionDefinition a) =>
        [.. (a.If ?? []).Select(g => new GuardView(g.Name, [.. (g.Inputs ?? new Dictionary<string, object?>()).Select(kv => $"{kv.Key}={kv.Value}")]))];

    // One row per distinct move: rows that differ only in their origin share one, listing every state it leaves from.
    private IReadOnlyList<TransitionView> Moves(string type, bool full) =>
        [.. Of(type).Where(a => !Claims(a))
            .Select(a => (From: a.From, Row: Row(a, full)))
            .GroupBy(m => JsonSerializer.Serialize(m.Row))
            .Select(g => g.First().Row with { From = [.. g.Select(m => m.From).Distinct()] })];

    private TransitionView Row(ActionDefinition a, bool full)
    {
        var to = TargetOf(a);
        var returns = a.Do?.Any(c => c.Name == LogNames.Return) == true;
        var needs = Requirements.Of(a);
        var output = new Dictionary<string, IReadOnlyList<string>>
        {
            ["fields"] = needs?.Fields ?? [],
            ["parts"] = needs?.Binds.Select(b => b.Part).ToList() ?? [],
        }.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        return new TransitionView(
            [],
            to,
            returns ? true : null,
            Trigger(a),
            a.Roles.ToHashSet().SetEquals(roles) ? [Everyone] : a.Roles,
            null,
            output,
            to is null && !returns ? true : null,
            null,
            full ? Guards(a) : null,
            null);
    }

    private string Mermaid(string type) => new EngineDiagram(actions, initials, terminal, reads).Render(type, DiagramDetail.Summary);
}

// What a role may file: the type is the name; the schema is the one the create action validates; binds are the properties it stores as parts.
public sealed record CreateOfferView(string Type, JsonElement? Schema, IReadOnlyList<MoveBind> Binds);

public sealed class EngineWorkflowFlow(EngineWorkflowReport report, IActorContext session) : IWorkflowFlow
{
    public Task<Outcome<object>> RunAsync(string? type, string? view, CancellationToken ct) =>
        Task.FromResult(report.Run(type, view, session.Actor.Role.Value));
}
