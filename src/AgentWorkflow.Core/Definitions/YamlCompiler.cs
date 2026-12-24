using static AgentWorkflow.Core.Definitions.YamlReads;

using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Commands;

namespace AgentWorkflow.Core.Definitions;

// Neutral tree -> LoadedDefinition. Throws YamlLoadException on the first problem (caught by the loader).
internal sealed class YamlCompiler
{
    private const string Everyone = "everyone";
    private const string SystemRole = "system";

    private static readonly string[] TopKeys = ["initial", "states", "terminal", "role-sets", "commands", "moves", "templates", "actions"];
    private static readonly string[] CommandKeys = ["effect", "exec", "args", "inputs", "ok-exit", "json", "timeout", "env", "max-output", "cwd"];
    private static readonly string[] MoveKeys = ["trigger", "from", "to", "roles"];
    private static readonly string[] TemplateKeys = ["from", "on", "roles", "if", "before", "do", "after"];
    private static readonly string[] ActionKeys = ["name", "uses", .. TemplateKeys];
    private static readonly string[] CallKeys = ["command", "inputs", "as", "if", "link", "fire"];

    private readonly YMap _top;
    private readonly List<string> _states = [];
    private readonly HashSet<string> _terminal = [];
    private readonly Dictionary<string, IReadOnlyList<string>> _roleSets = new(StringComparer.Ordinal);
    private IReadOnlyList<string> _everyone = [];
    private readonly Dictionary<string, YMap> _templates = new(StringComparer.Ordinal);
    private ICommandRegistry _registry = null!;

    private readonly IReadOnlyList<ICommandSource> _extra;

    private YamlCompiler(YMap top, IReadOnlyList<ICommandSource> extra) => (_top, _extra) = (top, extra);

    public static LoadedDefinition Compile(YNode? root, IReadOnlyList<ICommandSource>? extra = null)
    {
        if (root is null) throw YamlLoadException.At("invalid-value", "", "document is empty");
        return new YamlCompiler(Map(root, "", TopKeys), extra ?? []).Run();
    }

    private LoadedDefinition Run()
    {
        var initial = Str(Req(_top, "initial", ""), "initial");
        ReadStates();
        if (!_states.Contains(initial)) throw YamlLoadException.At("unknown-state", "initial", $"unknown state '{initial}'");
        ReadTerminal();
        ReadRoleSets();
        _everyone = CollectRoles();

        var commands = ReadCommands();
        var built = CommandRegistry.Build([new BuiltIns(), new ProcessCommandSource(commands), .. _extra]);
        if (!built.IsOk) throw YamlLoadException.At(built.Violation!.Code, "commands", built.Violation.Message);
        _registry = built.Value!;

        ReadTemplates();
        var moves = ReadMoves();
        var machine = new StateMachine(initial, _states, [.. moves.Select(m => m.Move)]);
        var explicitActions = ReadActions();
        var lowered = StateMachineLowering.Lower(machine);

        var all = explicitActions.Select(a => (Action: a.Action, a.Path))
            .Concat(lowered.Select((a, i) => (Action: a, Path: moves[i].Path)))
            .ToList();
        CheckNames(all);
        foreach (var (action, path) in all)
        {
            if (ActionChecker.Check(action, _registry) is { } v)
                throw YamlLoadException.At(v.Code, path, v.Message);
        }

        return new LoadedDefinition(machine, [.. all.Select(a => a.Action)], commands, _registry, [.. _states.Where(_terminal.Contains)]);
    }

    private static void CheckNames(List<(ActionDefinition Action, string Path)> all)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (action, path) in all)
        {
            if (!seen.Add(action.Name))
                throw YamlLoadException.At("duplicate-name", path, $"duplicate action name '{action.Name}'");
        }
    }

    // ---- states, roles ----

    private void ReadStates()
    {
        var states = StrList(Req(_top, "states", ""), "states");
        if (states.Count == 0) throw YamlLoadException.At("invalid-value", "states", "must not be empty");
        for (var i = 0; i < states.Count; i++)
        {
            if (_states.Contains(states[i]))
                throw YamlLoadException.At("duplicate-name", $"states[{i}]", $"duplicate state '{states[i]}'");
            _states.Add(states[i]);
        }
    }

    private void ReadTerminal()
    {
        if (Opt(_top, "terminal") is not { } node) return;
        var list = StrList(node, "terminal");
        for (var i = 0; i < list.Count; i++)
        {
            RequireState(list[i], $"terminal[{i}]");
            _terminal.Add(list[i]);
        }
    }

    private void RequireState(string state, string path)
    {
        if (!_states.Contains(state)) throw YamlLoadException.At("unknown-state", path, $"unknown state '{state}'");
    }

    private void ReadRoleSets()
    {
        if (Opt(_top, "role-sets") is not { } node) return;
        if (node is not YMap map) throw YamlLoadException.At("invalid-value", "role-sets", "expected a mapping");
        foreach (var (name, members) in map.Items)
        {
            var path = Join("role-sets", name);
            if (name == Everyone) throw YamlLoadException.At("duplicate-name", path, "'everyone' is built in");
            _roleSets[name] = StrList(members, path);
        }
    }

    // Every role named anywhere (moves, actions, templates, set members) plus "system". Tolerant: malformed shapes are reported later.
    private IReadOnlyList<string> CollectRoles()
    {
        var roles = new List<string>();
        foreach (var members in _roleSets.Values) roles.AddRange(members);

        var holders = new List<YNode>();
        foreach (var key in new[] { "moves", "actions" })
        {
            if (Opt(_top, key) is YSeq seq) holders.AddRange(seq.Items);
        }
        if (Opt(_top, "templates") is YMap templates) holders.AddRange(templates.Items.Values);

        foreach (var holder in holders)
        {
            if (holder is YMap { Items: var items } && items.TryGetValue("roles", out var r) && r is YSeq list)
            {
                roles.AddRange(list.Items.OfType<YScalar>().Select(s => s.Text)
                    .Where(t => t != Everyone && !t.StartsWith('@') && !_roleSets.ContainsKey(t)));
            }
        }

        roles.Add(SystemRole);
        return [.. roles.Distinct(StringComparer.Ordinal)];
    }

    private IReadOnlyList<string> Roles(YNode node, string path)
    {
        var result = new List<string>();
        foreach (var (name, i) in StrList(node, path).Select((n, i) => (n, i)))
        {
            result.AddRange(ExpandRole(name, $"{path}[{i}]"));
        }
        var roles = result.Distinct(StringComparer.Ordinal).ToList();
        if (roles.Count == 0) throw YamlLoadException.At("invalid-value", path, "roles must not be empty");
        return roles;
    }

    private IEnumerable<string> ExpandRole(string name, string path)
    {
        var set = name.StartsWith('@') ? name[1..] : name;
        if (set == Everyone) return _everyone;
        if (_roleSets.TryGetValue(set, out var members)) return members;
        if (name.StartsWith('@')) throw YamlLoadException.At("unknown-role-set", path, $"unknown role-set '{set}'");
        return [name];
    }

    // ---- commands ----

    private List<ProcessCommandDefinition> ReadCommands()
    {
        var result = new List<ProcessCommandDefinition>();
        if (Opt(_top, "commands") is not { } node) return result;
        if (node is not YMap map) throw YamlLoadException.At("invalid-value", "commands", "expected a mapping");
        foreach (var (name, body) in map.Items) result.Add(ReadCommand(name, body, Join("commands", name)));
        return result;
    }

    private static ProcessCommandDefinition ReadCommand(string name, YNode body, string path)
    {
        var m = Map(body, path, CommandKeys);
        var effectPath = Join(path, "effect");
        var effect = Str(Req(m, "effect", path), effectPath) switch
        {
            "reads" => Effect.Reads,
            "writes" => Effect.Writes,
            _ => throw YamlLoadException.At("invalid-value", effectPath, "expected 'reads' or 'writes'"),
        };

        var maxOutput = Opt(m, "max-output") is { } mo ? Int(mo, Join(path, "max-output")) : 65536;
        if (maxOutput <= 0) throw YamlLoadException.At("invalid-value", Join(path, "max-output"), "must be positive");

        return new ProcessCommandDefinition(
            name,
            effect,
            Str(Req(m, "exec", path), Join(path, "exec")),
            Opt(m, "args") is { } a ? StrList(a, Join(path, "args")) : [],
            ReadPatterns(m, path),
            Opt(m, "ok-exit") is { } ok ? [.. Seq(ok, Join(path, "ok-exit")).Select((n, i) => Int(n, $"{Join(path, "ok-exit")}[{i}]"))] : [0],
            Opt(m, "json") is { } j && Bool(j, Join(path, "json")),
            Opt(m, "timeout") is { } t ? Duration(t, Join(path, "timeout")) : null,
            Opt(m, "env") is { } e ? StrList(e, Join(path, "env")) : null,
            maxOutput,
            OptStr(m, "cwd", path));
    }

    private static Dictionary<string, string> ReadPatterns(YMap command, string path)
    {
        var patterns = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Opt(command, "inputs") is not { } node) return patterns;
        var inputsPath = Join(path, "inputs");
        if (node is not YMap map) throw YamlLoadException.At("invalid-value", inputsPath, "expected a mapping");
        foreach (var (input, pattern) in map.Items)
        {
            var p = Join(inputsPath, input);
            var text = pattern is YScalar s ? s.Text : throw YamlLoadException.At("invalid-value", p, "expected a regex string");
            ValidPattern(text, p);
            patterns[input] = text;
        }
        return patterns;
    }

    // ---- moves ----

    private List<(StateMove Move, string Path)> ReadMoves()
    {
        var result = new List<(StateMove, string)>();
        if (Opt(_top, "moves") is not { } node) return result;
        foreach (var (item, i) in Seq(node, "moves").Select((n, i) => (n, i)))
        {
            var path = $"moves[{i}]";
            var m = Map(item, path, MoveKeys);
            var trigger = Str(Req(m, "trigger", path), Join(path, "trigger"));
            var to = Str(Req(m, "to", path), Join(path, "to"));
            RequireState(to, Join(path, "to"));
            var roles = Roles(Req(m, "roles", path), Join(path, "roles"));

            var fromPath = Join(path, "from");
            var from = Str(Req(m, "from", path), fromPath);
            foreach (var source in ExpandFrom(from, fromPath))
                result.Add((new StateMove(trigger, source, to, roles), path));
        }
        return result;
    }

    private IEnumerable<string> ExpandFrom(string from, string path)
    {
        if (from == "non-terminal") return _states.Where(s => !_terminal.Contains(s));
        if (from == "all" && !_states.Contains("all")) throw YamlLoadException.At("unsupported", path, "renamed to 'non-terminal'");
        RequireState(from, path);
        if (_terminal.Contains(from)) throw YamlLoadException.At("terminal-exit", path, $"cannot move out of terminal state '{from}'");
        return [from];
    }

    // ---- templates, actions ----

    private void ReadTemplates()
    {
        if (Opt(_top, "templates") is not { } node) return;
        if (node is not YMap map) throw YamlLoadException.At("invalid-value", "templates", "expected a mapping");
        foreach (var (name, body) in map.Items) _templates[name] = Map(body, Join("templates", name), TemplateKeys);
    }

    private List<(ActionDefinition Action, string Path)> ReadActions()
    {
        var result = new List<(ActionDefinition, string)>();
        if (Opt(_top, "actions") is not { } node) return result;
        foreach (var (item, i) in Seq(node, "actions").Select((n, i) => (n, i)))
        {
            var path = $"actions[{i}]";
            result.Add((ReadAction(Map(item, path, ActionKeys), path), path));
        }
        return result;
    }

    private ActionDefinition ReadAction(YMap action, string path)
    {
        var name = Str(Req(action, "name", path), Join(path, "name"));
        var m = WithTemplate(action, path);

        var fromPath = Join(path, "from");
        var from = Str(Req(m, "from", path), fromPath);
        RequireState(from, fromPath);

        return new ActionDefinition(
            name,
            from,
            ReadOn(Req(m, "on", path), Join(path, "on")),
            Roles(Req(m, "roles", path), Join(path, "roles")),
            ReadGuards(m, path),
            ReadCalls(m, "before", path),
            ReadCalls(m, "do", path),
            ReadCalls(m, "after", path));
    }

    // Template keys fill in what the action omits; action keys win and lists are replaced.
    private YMap WithTemplate(YMap action, string path)
    {
        if (OptStr(action, "uses", path) is not { } uses) return action;
        if (!_templates.TryGetValue(uses, out var template))
            throw YamlLoadException.At("unknown-template", Join(path, "uses"), $"unknown template '{uses}'");

        var merged = new Dictionary<string, YNode>(template.Items, StringComparer.Ordinal);
        foreach (var (key, value) in action.Items.Where(p => p.Key is not ("name" or "uses"))) merged[key] = value;
        return new YMap(merged);
    }

    private static EventMatch ReadOn(YNode node, string path)
    {
        var m = Map(node, path, "event", "data");
        var name = Str(Req(m, "event", path), Join(path, "event"));
        if (Opt(m, "data") is not { } data) return new EventMatch(name);
        if (data is not YMap) throw YamlLoadException.At("invalid-value", Join(path, "data"), "expected a mapping");
        return new EventMatch(name, (Dictionary<string, object?>)YamlTree.ToValue(data)!);
    }

    // Action `if`: one call, or a list that must all pass.
    private IReadOnlyList<CommandCall>? ReadGuards(YMap m, string path)
    {
        if (Opt(m, "if") is not { } node) return null;
        return node is YSeq ? ReadCalls(m, "if", path) : [ReadCall(node, Join(path, "if"))];
    }

    private IReadOnlyList<CommandCall>? ReadCalls(YMap m, string key, string path)
    {
        if (Opt(m, key) is not { } node) return null;
        var listPath = Join(path, key);
        return [.. Seq(node, listPath).Select((n, i) => ReadCall(n, $"{listPath}[{i}]"))];
    }

    private CommandCall ReadCall(YNode node, string path)
    {
        var m = Map(node, path, CallKeys);
        var name = Str(Req(m, "command", path), Join(path, "command"));
        if (!_registry.Find(name).IsOk)
            throw YamlLoadException.At("unknown-command", Join(path, "command"), $"unknown command '{name}'");

        Dictionary<string, object?>? inputs = null;
        if (Opt(m, "inputs") is { } raw)
        {
            if (raw is not YMap) throw YamlLoadException.At("invalid-value", Join(path, "inputs"), "expected a mapping");
            inputs = (Dictionary<string, object?>)YamlTree.ToValue(raw)!;
            CheckTransitionTarget(name, raw, Join(path, "inputs"));
        }

        return new CommandCall(
            name,
            inputs,
            OptStr(m, "as", path),
            Opt(m, "if") is { } cond ? ReadCall(cond, Join(path, "if")) : null,
            OptStr(m, "link", path),
            OptStr(m, "fire", path));
    }

    // transition(to: literal) must name a declared state; "$ref" values resolve at run time.
    private void CheckTransitionTarget(string command, YNode inputs, string path)
    {
        if (command != "transition") return;
        if (((YMap)inputs).Items.GetValueOrDefault("to") is YScalar { Text: var to } && !to.StartsWith('$'))
            RequireState(to, Join(path, "to"));
    }
}
