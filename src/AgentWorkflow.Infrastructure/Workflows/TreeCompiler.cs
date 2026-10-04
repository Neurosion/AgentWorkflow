using System.Text.Json;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Infrastructure.Workflows;

// Expands the state-tree format into the flat WorkflowDto the mapper reads: role sets, templates, the `all` state,
// per-role `as` overrides and keyed guards are resolved here, so nothing downstream knows the tree exists.
internal sealed class TreeCompiler(YamlTree yaml)
{
    public const string EveryoneSet = "everyone";

    public const string ClaimersSet = "claimers";

    public const string AllState = "all";

    public const string Origin = "origin";

    // `when: {lease: expired}` marks the system action that takes back an item whose lease lapsed.
    private const string LeaseKey = "lease";

    private const string Expired = "expired";

    private readonly List<Violation> _violations = [];

    private IReadOnlyDictionary<string, IReadOnlyList<string>> _sets = new Dictionary<string, IReadOnlyList<string>>();

    private TreeDto _tree = new();

    public IReadOnlyList<Violation> Violations => _violations;

    public WorkflowDto Compile(TreeDto tree)
    {
        _tree = tree;
        _sets = RoleSets(tree);
        var types = tree.Types.ToDictionary(t => t.Key, t => Type(t.Key, t.Value));
        return new WorkflowDto
        {
            Id = tree.Id,
            FlagType = tree.FlagType,
            FindingType = tree.FindingType,
            Types = types,
            Cascade = tree.Cascade,
            Fields = tree.Fields,
            Children = tree.Children,
            Rollups = tree.Rollups,
            PathSets = tree.PathSets,
            Links = tree.Links,
        };
    }

    // Everyone is every declared role; claimers is every role that holds a leasing action.
    private Dictionary<string, IReadOnlyList<string>> RoleSets(TreeDto tree)
    {
        var sets = new Dictionary<string, IReadOnlyList<string>>(tree.RoleSets)
        {
            [EveryoneSet] = tree.Roles,
        };
        foreach (var reserved in new[] { EveryoneSet, ClaimersSet }.Where(tree.RoleSets.ContainsKey))
        {
            _violations.Add(yaml.At(YamlPath.Key("role-sets", reserved), ViolationCode.Rejected, $"Role set '{reserved}' is built in."));
        }

        var leasing = Actions(tree).Where(a => a.Lease is not null).SelectMany(a => a.Roles ?? []);
        sets[ClaimersSet] = [.. leasing.Where(r => !sets.ContainsKey(r)).Distinct()];
        return sets;
    }

    // Every action as it will merge with its template, so a claim that only names its roles still counts as leasing.
    private static IEnumerable<TreeActionDto> Actions(TreeDto tree)
    {
        var declared = tree.Actions.Values.OfType<TreeActionDto>();
        var used = tree.Types.Values.SelectMany(t => t.States.Values).Where(s => s is not null)
            .SelectMany(s => s!.Actions)
            .Select(pair => (Body: pair.Value, Template: tree.Actions.GetValueOrDefault(pair.Value?.Uses ?? pair.Key)))
            .Select(pair => pair.Body is null ? pair.Template : pair.Template is null ? pair.Body : Overlay(pair.Template, pair.Body))
            .OfType<TreeActionDto>();
        return declared.Concat(used);
    }

    private ItemTypeDto Type(string name, TreeTypeDto type)
    {
        var path = YamlPath.Key("types", name);
        var statesPath = YamlPath.Key(path, "states");
        var shared = type.States.TryGetValue(AllState, out var all) ? all : null;
        var transitions = new List<TransitionDto>();
        foreach (var (stateName, state) in type.States.Where(s => s.Key != AllState))
        {
            var statePath = YamlPath.Key(statesPath, stateName);
            var terminal = state?.Kind == "terminal";
            var own = state?.Actions ?? [];
            var inherited = terminal ? [] : shared?.Actions ?? [];
            foreach (var clash in own.Keys.Where(inherited.ContainsKey))
            {
                _violations.Add(yaml.At(YamlPath.Key(YamlPath.Key(statePath, "actions"), clash), ViolationCode.Rejected,
                    $"State '{stateName}' declares '{clash}', which the '{AllState}' state already adds to every state."));
            }

            if (!terminal && own.Count + inherited.Count == 0)
            {
                _violations.Add(yaml.At(statePath, ViolationCode.Rejected, $"State '{stateName}' of {name} has no actions, so an item entering it could never leave."));
            }

            foreach (var (action, body) in own)
            {
                transitions.AddRange(Expand(type, stateName, state, action, body, YamlPath.Key(YamlPath.Key(statePath, "actions"), action), false));
            }

            foreach (var (action, body) in inherited)
            {
                var from = YamlPath.Key(YamlPath.Key(YamlPath.Key(statesPath, AllState), "actions"), action);
                transitions.AddRange(Expand(type, stateName, state, action, body, from, true));
            }
        }

        return new ItemTypeDto
        {
            IdSuffix = type.IdSuffix,
            FileScope = type.FileScope,
            Initial = type.Initial,
            States = [.. type.States.Where(s => s.Key != AllState).Select(s => new StateDto
            {
                Name = s.Key,
                Kind = s.Value?.Kind,
                SatisfiesDependencies = s.Value?.SatisfiesDependencies ?? false,
                SatisfiesSiblings = s.Value?.SatisfiesSiblings ?? false,
            })],
            Transitions = transitions,
            Derived = type.Derived,
        };
    }

    private IEnumerable<TransitionDto> Expand(
        TreeTypeDto type, string from, TreeStateDto? state, string action, TreeActionDto? body, string path, bool shared)
    {
        var merged = Merge(action, body, path);
        if (merged is null)
        {
            return [];
        }

        var roles = Roles(merged.Roles, path);
        // A claim with no `to` only takes the lease where the item already is.
        if (merged.To is null && merged.Lease is null)
        {
            _violations.Add(yaml.At(path, ViolationCode.Rejected, $"Action '{action}' has no 'to'."));
            return [];
        }

        // Output comes from the state unless the action says otherwise; a claim and the `all` actions take none.
        var inherits = !shared && merged.Lease is null;
        return roles
            .GroupBy(role => Resolve(merged, role, from, state, inherits))
            .Select(group => Emit(type, from, action, group.Key, [.. group], state, path))
            .ToList();
    }

    private TransitionDto Emit(
        TreeTypeDto type, string from, string action, Resolved resolved, IReadOnlyList<string> roles, TreeStateDto? state, string path)
    {
        var toOrigin = resolved.To == Origin;
        var onExpiry = resolved.When is { Count: 1 } when && when.TryGetValue(LeaseKey, out var held) && held.ValueKind == JsonValueKind.String && held.GetString() == Expired;
        var lease = resolved.Lease is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

        // A claim's holder reads the state it lands in: the origin itself for a self-loop.
        var landing = toOrigin || resolved.To == from ? state : type.States.GetValueOrDefault(resolved.To!);
        var context = resolved.Lease is null ? null : roles.Select(r => ContextOf(landing, r)).FirstOrDefault(c => c is not null);
        return new TransitionDto
        {
            From = [from],
            To = toOrigin ? null : resolved.To,
            ReturnToOrigin = toOrigin,
            Trigger = action,
            Roles = roles,
            When = onExpiry ? null : resolved.When,
            OnExpiry = onExpiry,
            Guards = Guards(resolved.Guards, path),
            Effects = resolved.Effects ?? [],
            Before = Runs(resolved.Before),
            After = Runs(resolved.After),
            KeepLease = resolved.KeepLease,
            KeepAssignee = resolved.KeepAssignee,
            Path = path,
            Claim = resolved.Lease is not null,
            Lease = lease,
            Context = context,
            Output = Output(resolved.Output),
            OutputSchema = resolved.Output?.Schema,
            Review = resolved.Output?.Feedback is { } feedback ? new ReviewDto { Feedback = feedback } : null,
        };
    }

    private static ContextDto? ContextOf(TreeStateDto? state, string role) =>
        state is null ? null : state.As.GetValueOrDefault(role)?.Context ?? state.Context;

    private static OutputDto? Output(TreeOutputDto? output) =>
        output is null
            ? null
            : new OutputDto
            {
                Sections = output.Sections ?? [],
                Activities = output.Activities ?? [],
                Resolves = output.Resolves ?? [],
                Relations = output.Relations ?? [],
                Children = output.Children ?? [],
            };

    // The most specific layer that sets a key wins: the action's `as` for the role, the action, the state's `as`, the state.
    private static Resolved Resolve(TreeActionDto action, string role, string from, TreeStateDto? state, bool inherits)
    {
        var own = action.As.GetValueOrDefault(role);
        return new Resolved(
            own?.To ?? action.To ?? from,
            own?.When ?? action.When,
            own?.Guards ?? action.Guards,
            own?.Output ?? action.Output ?? (inherits ? state?.As.GetValueOrDefault(role)?.Output ?? state?.Output : null),
            own?.Effects ?? action.Effects,
            own?.Before ?? action.Before,
            own?.After ?? action.After,
            own?.Lease ?? action.Lease,
            own?.KeepLease ?? action.KeepLease ?? false,
            own?.KeepAssignee ?? action.KeepAssignee ?? false);
    }

    // A body overlays the template it names with `uses`, or else the one named like the action; explicit keys replace the template whole.
    private TreeActionDto? Merge(string action, TreeActionDto? body, string path)
    {
        var name = body?.Uses ?? action;
        if (!_tree.Actions.TryGetValue(name, out var template) || template is null)
        {
            if (body is not null && body.Uses is null)
            {
                return body;
            }

            _violations.Add(yaml.At(path, ViolationCode.Rejected, $"Action '{action}' uses template '{name}', which is not declared under 'actions'."));
            return null;
        }

        return body is null ? template : Overlay(template, body);
    }

    private static TreeActionDto Overlay(TreeActionDto template, TreeActionDto body) =>
        new()
        {
            Roles = body.Roles ?? template.Roles,
            To = body.To ?? template.To,
            When = body.When ?? template.When,
            Guards = body.Guards ?? template.Guards,
            Output = body.Output ?? template.Output,
            Effects = body.Effects ?? template.Effects,
            Before = body.Before ?? template.Before,
            After = body.After ?? template.After,
            Lease = body.Lease ?? template.Lease,
            KeepLease = body.KeepLease ?? template.KeepLease,
            KeepAssignee = body.KeepAssignee ?? template.KeepAssignee,
            As = template.As.Concat(body.As).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value),
        };

    private List<string> Roles(IReadOnlyList<string>? names, string path)
    {
        var roles = new List<string>();
        foreach (var name in names ?? [])
        {
            if (_sets.TryGetValue(name, out var set))
            {
                roles.AddRange(set);
            }
            else if (_tree.Roles.Contains(name) || name == WorkflowRoles.System.Value)
            {
                roles.Add(name);
            }
            else
            {
                _violations.Add(yaml.At(path, ViolationCode.Rejected, $"'{name}' is neither a declared role nor a role set."));
            }
        }

        return [.. roles.Distinct()];
    }

    // A list is positional args; a one-key map flattens to `kind.key`.
    private List<GuardDto> Guards(Dictionary<string, JsonElement>? guards, string path)
    {
        var result = new List<GuardDto>();
        foreach (var (kind, value) in guards ?? [])
        {
            var name = kind;
            var args = value;
            if (value.ValueKind == JsonValueKind.Object)
            {
                var only = value.EnumerateObject().Single();
                (name, args) = ($"{kind}.{only.Name}", only.Value);
            }

            result.Add(new GuardDto { Name = name, Args = Names(args, YamlPath.Key(YamlPath.Key(path, "guards"), kind)) });
        }

        return result;
    }

    private List<string> Names(JsonElement value, string path)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return [];
            case JsonValueKind.String:
                return [value.GetString()!];
            case JsonValueKind.Array when value.EnumerateArray().All(e => e.ValueKind is JsonValueKind.String or JsonValueKind.Number):
                return [.. value.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText())];
            default:
                _violations.Add(yaml.At(path, ViolationCode.Rejected, "Guard arguments are names or counts: a list, one name, or nothing."));
                return [];
        }
    }

    private static List<RunDto> Runs(List<TreeRunDto>? runs) =>
        [.. (runs ?? []).Select(r => new RunDto { Command = r.Command, With = r.With })];

    // Roles whose resolved keys are the same objects share one transition.
    private sealed record Resolved(
        string? To,
        Dictionary<string, JsonElement>? When,
        Dictionary<string, JsonElement>? Guards,
        TreeOutputDto? Output,
        List<EffectDto>? Effects,
        List<TreeRunDto>? Before,
        List<TreeRunDto>? After,
        JsonElement? Lease,
        bool KeepLease,
        bool KeepAssignee);
}
