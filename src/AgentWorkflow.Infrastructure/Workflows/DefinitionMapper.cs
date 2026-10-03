using System.Text.Json;
using System.Xml;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Infrastructure.Workflows;

// DTO → Domain inputs. Shape and closed values are already schema-checked; only guard names and lease
// values need the loaded context, and the Domain checks every cross-reference itself.
internal sealed class DefinitionMapper(YamlTree tree, GuardResolver guards, JsonLogicExpressionCompiler expressions, TimeSpan defaultLease, ICommandCatalog? commands = null)
{
    private readonly List<Violation> _violations = [];

    public IReadOnlyList<Violation> Violations => _violations;

    public Outcome<WorkflowDefinition> Map(WorkflowDto dto)
    {
        var types = dto.Types.Select(t => Type(t.Key, t.Value)).ToList();
        var result = WorkflowDefinition.Create(
            new WorkflowId(Required(dto.Id)),
            types,
            Name(dto.FlagType),
            Name(dto.FindingType),
            dto.Children.SelectMany(r => r.Child.Select(c => new ChildRule(new(r.Parent), new(c)))),
            dto.Rollups.Gates.Select(Gate),
            dto.Rollups.Advances.Select(a => new AdvanceRule(new(a.Child), Selector(Required(a.States)), new(a.Parent), new(a.Trigger))),
            dto.Cascade?.MaxSteps is { } steps ? new CascadeSettings(steps) : null);

        IReadOnlyList<Violation> all = [.. _violations, .. result is Outcome<WorkflowDefinition>.Failed f ? f.Violations : []];
        return all.Count == 0 ? result : Outcome.Fail<WorkflowDefinition>(all);
    }

    private ItemTypeDefinition Type(string name, ItemTypeDto dto)
    {
        var path = YamlPath.Key("types", name);
        var stages = dto.Stages.Select((s, i) => Stage(s, YamlPath.Index(YamlPath.Key(path, "stages"), i))).ToList();
        var states = dto.States.Select(State).ToList();
        var transitions = dto.Transitions
            .SelectMany((t, i) => Transitions(t, YamlPath.Index(YamlPath.Key(path, "transitions"), i), stages, states))
            .ToList();
        return new(
            new(name),
            dto.IdSuffix,
            new(Required(dto.Initial)),
            states,
            transitions,
            stages,
            [.. dto.Derived.Select(Derived)],
            dto.FileScope);
    }

    private static StateDefinition State(StateDto dto) =>
        new(new(dto.Name), dto.Kind is { } kind ? ClosedValues<StateKind>.Parse(kind) : StateKind.Normal, dto.SatisfiesDependencies, dto.SatisfiesSiblings);

    // One transition per `from`. The stage schema checks the stage role's submit only, so the other roles'
    // share (obsolete, cancel, a human confirm) is split off without it. Abandoning the item (a terminal target
    // that satisfies no dependency) produces no stage output, so it carries no schema guard for any role.
    private IEnumerable<TransitionDefinition> Transitions(
        TransitionDto dto, string path, IReadOnlyList<StageDefinition> stages, IReadOnlyList<StateDefinition> states)
    {
        path = dto.Path ?? path;
        var declared = dto.Guards.Select((g, j) => Guard(g, YamlPath.Index(YamlPath.Key(path, "guards"), j))).ToList();
        TransitionTarget target = dto.ReturnToOrigin ? TransitionTarget.ReturnToOrigin.Instance : new TransitionTarget.State(new(Required(dto.To)));
        var when = dto.When?.Single() is { } w ? new OutputMatch(w.Key, Text(w.Value)) : null;
        var roles = dto.Roles.Select(r => new RoleName(r)).ToList();
        var effects = dto.Effects.Select((e, j) => Effect(e, YamlPath.Index(YamlPath.Key(path, "effects"), j))).ToList();
        var runs = dto.Run.Select((r, j) => Run(r, YamlPath.Index(YamlPath.Key(path, dto.Compiled ? "before" : "run"), j))).ToList();
        var after = dto.After.Select((r, j) => Run(r, YamlPath.Index(YamlPath.Key(path, "after"), j))).ToList();
        if (after.Any(r => r.Records is not null))
        {
            _violations.Add(tree.At(YamlPath.Key(path, "after"), ViolationCode.CommandFailed, "An 'after' command runs once the transition is committed, so it may not record an activity."));
        }

        if (dto.Compiled)
        {
            var checks = dto.OutputSchema is { } schema && !declared.Any(g => g.Name == OutputSchemaGuard.GuardName)
                ? [.. declared, new GuardRef(OutputSchemaGuard.GuardName, [schema])]
                : declared;
            return dto.From.Select(from => new TransitionDefinition(new(from), target, new(dto.Trigger), roles, when, checks)
            {
                Effects = effects,
                Runs = runs,
                After = after,
                KeepLease = dto.KeepLease,
                OnExpiry = dto.OnExpiry,
                Output = dto.Output is { } output ? Output(output) : OutputMap.Empty,
                OutputSchema = dto.OutputSchema is { } s ? new SchemaRef(s) : null,
                Review = dto.Review is { } review ? Review(review) : null,
                Lease = dto.Claim ? new LeaseSpec(Lease(dto.Lease, YamlPath.Key(path, "lease"))) : null,
                Context = dto.Context is { } context ? new ContextSpec([.. context.Sections.Select(x => new SectionName(x))], [.. context.Parent.Select(x => new SectionName(x))]) : null,
            });
        }

        var asDeclared = declared.Any(g => g.Name == OutputSchemaGuard.GuardName) || Abandons(target, states);
        return dto.From.SelectMany<string, TransitionDefinition>(from =>
        {
            var state = new StateName(from);
            TransitionDefinition For(IReadOnlyList<RoleName> by, IReadOnlyList<GuardRef> checks) =>
                new(state, target, new(dto.Trigger), by, when, checks) { Effects = effects, Runs = runs, After = after, KeepLease = dto.KeepLease };

            if (asDeclared || stages.FirstOrDefault(s => s.State == state) is not { OutputSchema: { } schema, Role: var owner } || !roles.Contains(owner))
            {
                return [For(roles, declared)];
            }

            var owned = For([owner], [.. declared, new(OutputSchemaGuard.GuardName, [schema.Value])]);
            var others = roles.Where(r => r != owner).ToList();
            return others.Count == 0 ? [owned] : [owned, For(others, declared)];
        });
    }

    private static bool Abandons(TransitionTarget target, IReadOnlyList<StateDefinition> states) =>
        target is TransitionTarget.State { Name: var name }
        && states.FirstOrDefault(s => s.Name == name) is { Kind: var kind, SatisfiesDependencies: false }
        && kind == StateKind.Terminal;

    // A workflow may only name commands the server config declares, and must supply their required inputs and no others.
    private RunRef Run(RunDto dto, string path)
    {
        var spec = commands?.Find(dto.Command);
        if (spec is null)
        {
            var missing = commands?.Missing(dto.Command) ?? [];
            _violations.Add(tree.At(path, ViolationCode.CommandFailed, missing.Count > 0
                ? $"Command '{dto.Command}' is unavailable on this server: {string.Join("; ", missing)}."
                : $"Command '{dto.Command}' is not configured on this server."));
        }
        else
        {
            var missing = spec.Inputs.Where(i => i.Value.MustBeSupplied && !dto.With.ContainsKey(i.Key)).Select(i => i.Key).ToList();
            var unknown = dto.With.Keys.Where(k => !spec.Inputs.ContainsKey(k)).ToList();
            if (missing.Count + unknown.Count > 0)
            {
                _violations.Add(tree.At(path, ViolationCode.CommandFailed,
                    $"Command '{dto.Command}' inputs: missing [{string.Join(", ", missing)}], unknown [{string.Join(", ", unknown)}]; it takes [{string.Join(", ", spec.Inputs.Keys)}]."));
            }
        }

        return new(dto.Command, [.. dto.With.Select(w => new RunArg(w.Key, w.Value))], spec?.Records is { } kind ? new ActivityKind(kind) : null);
    }

    private EffectDefinition Effect(EffectDto dto, string path) =>
        new(
            ClosedValues<EffectTarget>.Parse(dto.Target),
            [.. dto.Types.Select(t => new ItemTypeName(t))],
            dto.States is { } states ? Selector(states) : null,
            dto.Set.ToDictionary(p => new ItemField(p.Key), p => Expression(p.Value, YamlPath.Key(YamlPath.Key(path, "set"), p.Key))))
        {
            Relation = dto.Relation is { } relation ? new RelationKind(relation) : null,
            Record = dto.Record is { } r ? new RecordPayload(new ActivityKind(r.Kind), new ActivityOutcome(r.Outcome), r.Note) : null,
        };

    private IValueExpression Expression(JsonElement value, string path)
    {
        switch (expressions.Compile(JsonSerializer.SerializeToNode(value)))
        {
            case Outcome<IValueExpression>.Ok ok:
                return ok.Value;
            case Outcome<IValueExpression>.Failed failed:
                _violations.AddRange(failed.Violations.Select(v => tree.At(path, v.Code, v.Message)));
                return new LiteralExpression(null);
            default:
                throw new InvalidOperationException("Unknown outcome.");
        }
    }

    private GuardRef Guard(GuardDto dto, string path)
    {
        var guard = new GuardRef(dto.Name, dto.Args);
        if (guards.TryResolve(guard) is Outcome<IGuard>.Failed failed)
        {
            _violations.AddRange(failed.Violations.Select(v => tree.At(path, v.Code, v.Message)));
        }

        return guard;
    }

    private StageDefinition Stage(StageDto dto, string path) =>
        new(
            new(dto.State),
            new(dto.Role),
            Lease(dto.Lease, YamlPath.Key(path, "lease")),
            [.. dto.Projection.Select(s => new SectionName(s))],
            [.. dto.ParentProjection.Select(s => new SectionName(s))],
            [.. dto.ParentStates.Select(s => new StateName(s))],
            dto.OutputSchema is { } schema ? new SchemaRef(schema) : null,
            Output(dto.Output),
            dto.Review is { } review ? Review(review) : null);

    private static OutputMap Output(OutputDto dto) =>
        new(
            dto.Sections.ToDictionary(p => p.Key, p => new SectionName(p.Value)),
            [.. dto.Activities.Select(a => new ActivityKind(a))],
            [.. dto.Resolves.Select(a => new ResolveRule(new ActivityKind(a.Kind), a.Cite == "each"))],
            [.. dto.Relations.Select(r => new RelationKind(r))],
            [.. dto.Children.Select(c => new ItemTypeName(c))]);

    private static ReviewSettings Review(ReviewDto dto) =>
        new(Feedback(dto.Feedback), Name(dto.ActivityKind, v => new ActivityKind(v)));

    // Bare child-items stays null: the Domain resolves it to the definition's finding type.
    private static FeedbackMode? Feedback(FeedbackDto? dto) => dto switch
    {
        null => null,
        { Mode: FeedbackModes.ActivityRecords } => FeedbackMode.ActivityRecords.Instance,
        { Mode: FeedbackModes.ChildItems, FindingType: null } => null,
        { Mode: FeedbackModes.ChildItems, FindingType: { } type } => new FeedbackMode.ChildItems(new(type)),
        _ => throw new InvalidOperationException($"'{dto.Mode}' is not a feedback mode; workflow.schema.json and the loader disagree."),
    };

    // The schema checks the ISO 8601 form; the range can still overflow a TimeSpan.
    private TimeSpan Lease(string? lease, string path)
    {
        if (lease is null)
        {
            return defaultLease;
        }

        try
        {
            return XmlConvert.ToTimeSpan(lease);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            _violations.Add(tree.At(path, ViolationCode.SchemaInvalid, $"Lease '{lease}' is not a usable duration: {ex.Message}"));
            return defaultLease;
        }
    }

    private static DerivedStateRule Derived(DerivedDto dto) =>
        new(new(dto.Name), Name(dto.State, v => new StateName(v)), [.. dto.When.Select(Condition)]);

    private static DerivedCondition Condition(ConditionDto dto) =>
        dto switch
        {
            { Activity: { } activity } => new DerivedCondition.Activity(new(activity), new(Required(dto.Outcome)), dto.Unresolved),
            { Lease: { } lease } => new DerivedCondition.Lease(lease == "held"),
            _ => Quantified(dto, (quantifier, selector) => new DerivedCondition.Children(new(Required(dto.Child)), quantifier, selector)),
        };

    private static GateRule Gate(GateDto dto) =>
        Quantified(dto, (quantifier, selector) => new GateRule(
            new(dto.Parent), [.. dto.To.Select(s => new StateName(s))], [.. dto.Child.Select(c => new ItemTypeName(c))], quantifier, selector, dto.Min));

    private static T Quantified<T>(IQuantified dto, Func<Quantifier, StateSelector, T> build) => dto switch
    {
        { AllIn: { } s } => build(Quantifier.AllIn, Selector(s)),
        { AnyIn: { } s } => build(Quantifier.AnyIn, Selector(s)),
        { NoneIn: { } s } => build(Quantifier.NoneIn, Selector(s)),
        _ => throw new InvalidOperationException("No quantifier; workflow.schema.json and the loader disagree."),
    };

    private static StateSelector Selector(SelectorDto dto) =>
        dto.Class is { } cls
            ? new StateSelector.Class(ClosedValues<StateClass>.Parse(cls))
            : new StateSelector.States(Required(dto.States).Select(s => new StateName(s)));

    // `when` compares scalars by JSON text (StageOutput.Matches), so non-strings keep their raw form.
    private static string Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    private static ItemTypeName? Name(string? value) => Name(value, v => new ItemTypeName(v));

    private static T? Name<T>(string? value, Func<string, T> create)
        where T : class =>
        value is null ? null : create(value);

    // The schema requires these; null here means schema and DTO drifted.
    private static T Required<T>(T? value)
        where T : class =>
        value ?? throw new InvalidOperationException($"Required {typeof(T).Name} missing; workflow.schema.json and the loader disagree.");
}
