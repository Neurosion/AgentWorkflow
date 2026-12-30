using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using static AgentWorkflow.Core.Definitions.YamlReads;

using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Commands;

[assembly: InternalsVisibleTo("AgentWorkflow.Tests")]

namespace AgentWorkflow.Core.Definitions;

// Product workflow YAML (a state -> action tree under `types:`) -> one LoadedDefinition per type.
// Each type is rewritten as engine YAML (initial/states/terminal/moves/actions) and compiled by YamlCompiler, so every
// check there applies. Triggers arrive as `submit` with data.trigger. Action name = "<state>/<trigger>".
// Events: an action with `on: child-settled | lease-expired` (name or list) runs on that engine/host event instead of a submit, so it
// is never a submit or `fire` target. It needs `system` in roles and carries no submit data (`lease`, `output`, `when` are refused).
// Guard order on an action: event guard (lease-expired), `lease` (lease-free), `when`, output guards, then the `if:` entries.
// Step order: the lowered move, claim, output writes, effects, return-to, then the `do:` entries. Rollups are plain actions: an advance is
// `on: child-settled` + `if: {children: ...}`, a gate is the same `if:` on every action that moves into the state.
// Lowered so far: roles, `to: <state>`, in-place (no `to`), `to: return` (back to the state before the current one, or to the entering
// action's `return-to`), the `all` pseudo-state, shared `actions:` templates (by bare name or `uses`). Any other action key fails with
// `unsupported`, so nothing is dropped silently. A state with no outgoing transition of its own is terminal (derived, not declared).
// No lease or assignee magic: a move never touches `claimed-by` or the assignee pin. Authors place `lease` (lease-take),
// `do: [lease-release | unassign | assign ...]` and the `lease-claimed-by` guard themselves; `CheckLeases` makes a forgotten
// release (`lease-leak`) or holder guard (`missing-holder-guard`) a load error.
public sealed class ProductYamlLoader(IEnumerable<ICommandSource>? extraSources = null, string defaultLease = "1h", string? schemaRoot = null,
    DefinitionLoadOptions? load = null)
{
    /// <summary>
    /// The `if:` entries an author may write, each with the conditions it lowers to. An entry is the only thing that switches its check on.
    /// A link's own `if: {command, ...}` entry is not listed: its condition is the catalog command the author names.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> GuardConditions { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        ["lease-claimed-by"] = ["lease-claimed-by"],
        ["lease-free"] = ["lease-free"],
        ["sections-present"] = ["part-has"],
        ["fields-present"] = ["output-requires"],
        ["no-unresolved"] = ["no-unresolved"],
        ["parent-in"] = ["parent-in"],
        ["children"] = ["children-all-in", "children-any-in", "children-none-in"],
        ["iterations"] = ["log-entered", "log-reached"],
        ["scope-within"] = ["scope-within"],
        ["scope-outside"] = ["scope-outside"],
        ["holds"] = ["part-holds"],
    };

    /// <summary>
    /// The conditions and steps the loader adds because a YAML key is present, by that key. Omitting the key leaves the check out. `links.cycles: false` adds the
    /// link constraint `acyclic`; `cascade.max-steps` sets the step limit that raises `cascade-limit` (a default limit applies without it). Neither is a command call.
    /// A `release` action also always carries `output-valid` with an empty object, so a release verdict cannot be filed.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> InjectedConditions { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        ["output.schema"] = ["output-valid"],
        ["output.ids"] = ["ids-are-children"],
        ["output.review"] = ["review-valid"],
        ["output.link-targets"] = ["link-targets-valid"],
        ["output.resolves"] = ["resolve-activities", "resolve-cited"],
        ["when"] = ["compare"],
        ["lease"] = ["lease-free", "lease-take"],
        ["on: lease-expired"] = ["lease-expired"],
        ["links.cycles"] = ["acyclic"],
        ["cascade.max-steps"] = ["cascade-limit"],
    };

    private static readonly string[] MetaKeys = [.. ProductYamlKeywords.Meta];
    private static readonly string[] TypeKeys = [.. ProductYamlKeywords.Type];
    private static readonly string[] StateKeys = [.. ProductYamlKeywords.State];
    private static readonly string[] ActionKeys = [.. ProductYamlKeywords.Action];
    // `blocking` is removed; the key check lets it through so ApplyLinks can name what replaced it.
    private static readonly string[] LinkKeys = [.. ProductYamlKeywords.Link, "blocking"];
    private static readonly string[] OutputKeys = [.. ProductYamlKeywords.Output];
    private static readonly string[] EffectKeys = [.. ProductYamlKeywords.Effect];
    private static readonly string[] GuardNames = [.. ProductYamlKeywords.Guard];

    /// <summary>The definition keys and guard names the docs may use. These are the lists the loader validates against. Used by the docs check to tell a definition word from a stray name.</summary>
    internal static IReadOnlySet<string> Vocabulary => VocabularySet.Value;

    // Lazy: the key arrays it reads are declared below this line, so a plain initializer would run first.
    private static readonly Lazy<IReadOnlySet<string>> VocabularySet = new(BuildVocabulary);

    private static IReadOnlySet<string> BuildVocabulary() => new HashSet<string>(
        [.. MetaKeys, .. TypeKeys, .. StateKeys, .. ActionKeys, .. LinkKeys, .. SharedForKeys, .. SharedFor, .. StateClasses, .. OutputKeys, .. EffectKeys, .. GuardNames],
        StringComparer.Ordinal);

    private const string LinkIfPointer = "removed: a link that must hold carries 'if:' (for example 'deps-satisfied'); a link that only records a relation is 'relates-to' with no 'if:'";
    private static readonly string[] StateClasses = ["terminal", "non-terminal", "satisfies-dependencies", "satisfies-siblings"];
    private static readonly string[] OnEventNames = [WorkflowEvents.ChildSettled, WorkflowEvents.LeaseExpired];

    // The part display hint of earlier formats: the part's schema shape decides how it reads, so the key is refused wherever it appears.
    private const string RenderKeyword = "aw-render";

    private static void RefuseRemovedKeyword(YNode node, string path)
    {
        switch (node)
        {
            case YMap map:
                foreach (var (key, child) in map.Items)
                {
                    if (key == RenderKeyword) throw YamlLoadException.At("unsupported", Join(path, key), $"`{RenderKeyword}` is no longer supported; remove it.");
                    RefuseRemovedKeyword(child, Join(path, key));
                }
                break;
            case YSeq seq:
                for (var i = 0; i < seq.Items.Count; i++) RefuseRemovedKeyword(seq.Items[i], $"{path}[{i}]");
                break;
        }
    }

    // The history, running version and deprecation list of the load in progress. The parse helpers are static, so the active load is
    // thread-local; Load sets it and clears it in a finally, and a load never yields while it runs.
    private sealed record LoadScope(DefinitionHistory History, PackageVersion Running, List<Violation> Deprecations);

    [ThreadStatic]
    private static LoadScope? _scope;

    private static LoadScope Scope => _scope ?? new LoadScope(DefinitionHistory.Shipped, PackageVersion.Running, []);

    private static DefinitionHistory History => Scope.History;

    private static YMap RenameKeys(HistoryContext context, YMap map, string path) =>
        Scope.History.RenameKeys(context, map, path, Scope.Running, Scope.Deprecations);

    private static string RenameValue(HistoryContext context, string value, string path) =>
        Scope.History.RenameValue(context, value, path, Scope.Running, Scope.Deprecations);

    // A node that is a mapping gets its renamed keys replaced; anything else is returned for the caller's own shape error.
    private static YNode RenameKeys(HistoryContext context, YNode node, string path) =>
        node is YMap map ? RenameKeys(context, map, path) : node;
    private static readonly Regex IsoDuration = new(@"\APT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?\z", RegexOptions.CultureInvariant, YamlReads.RegexTimeout);

    private readonly IReadOnlyList<ICommandSource> _extra = [.. extraSources ?? []];
    private readonly DefinitionLoadOptions options = load ?? DefinitionLoadOptions.Shipped;

    public Outcome<IReadOnlyDictionary<string, LoadedDefinition>> Load(string yaml)
    {
        var previous = _scope;
        var scope = new LoadScope(options.History, options.Running, []);
        _scope = scope;
        try
        {
            var root = YamlTree.Read(yaml ?? "") ?? throw YamlLoadException.At("invalid-value", "", "document is empty");
            RefuseRemovedKeyword(root, "");
            root = RenameKeys(HistoryContext.Root, root, "");
            var top = Map(root, "", [.. MetaKeys, .. History.Names(HistoryContext.Root)]);
            // `version` is an ordinary optional field: only 1 is valid.
            if (Opt(top, "version") is { } version && Int(version, "version") != 1)
                throw YamlLoadException.At("invalid-value", "version", "only version 1 is valid");
            if (History.FirstRemoved(HistoryContext.Root, top.Items.Keys) is var (rootKey, rootMessage))
                throw YamlLoadException.At("unsupported", rootKey, rootMessage);
            var id = OptStr(top, "id", "");
            var maxSteps = CascadeSteps(Opt(top, "cascade"));
            var pathSets = PathSets(Opt(top, "path-sets"));
            var templates = Opt(top, "actions") is { } t ? AsMap(t, "actions").Items : new Dictionary<string, YNode>();
            foreach (var (templateName, template) in templates)
                if (template is YMap templateMap) OptText(templateMap, "description", Join("actions", templateName));
            var roleSets = Opt(top, "role-sets");
            var result = new Dictionary<string, LoadedDefinition>(StringComparer.Ordinal);
            var types = AsMap(Req(top, "types", ""), "types");
            // Any effect may land on any type, so every type then needs the system `effect` handler.
            var handlesEffects = UsesEffects(root);
            var shapes = new Dictionary<string, Shape>(StringComparer.Ordinal);
            var roleMap = RoleMap.Of(Opt(top, "roles"), roleSets);
            foreach (var (name, body) in types.Items)
                shapes[name] = ShapeOf(TypeMap(body, Join("types", name)), Join("types", name), templates, roleMap);
            foreach (var (name, path) in shapes.Values.SelectMany(sh => sh.MissingExcepts))
                if (!templates.ContainsKey(name) && !shapes.Values.Any(sh => sh.Resolved.Any(a => a.Trigger == name || $"{a.State}/{a.Trigger}" == name)))
                    throw YamlLoadException.At("unknown-action", path, $"no action '{name}' in any type");
            roleMap.FillClaimers(shapes.Values);
            var warnings = new List<Violation>();
            var world = new World(shapes, roleMap, pathSets, PartsOf(top, shapes, warnings), warnings);
            var access = new RoleAccess(roleMap.All, RoleList(top, "definition-readers", roleMap), RoleList(top, "operators", roleMap));
            foreach (var (name, shape) in shapes)
            {
                shape.FileScope = FileScopeOf(shape, Join(Join("types", name), "file-scope"), world);
                foreach (var (path, part) in shape.ContextNames)
                    if (!world.Parts.Declares(part)) throw Undeclared(path, part);
                if (shape.HoldsNode is not null) shape.Constraints.AddRange(HoldsOf(shape.HoldsNode, shape.HoldsPath, world, [shape.Sets]));
            }
            ApplyPartRules(world);
            if (Opt(top, "links") is { } linksNode) ApplyLinks(linksNode, world);
            foreach (var shape in shapes.Values)
                foreach (var r in shape.Resolved.Where(r => r.Body.Items.ContainsKey("on")))
                    OnEvents(r.Body.Items["on"], Join(r.Path, "on"), r.Body, r.Path, world);
            foreach (var shape in shapes.Values)
                CheckAfterFire(shape);
            foreach (var (name, shape) in shapes)
                CheckLeases(name, shape, world);
            foreach (var (name, shape) in shapes)
            {
                var compiled = YamlCompiler.Compile(Lower(name, shape, world, roleSets, handlesEffects), _extra);
                CheckWrites(compiled, world);
                result[name] = compiled
                    with
                { Id = id, Descriptions = DescriptionsOf(name, shape), TypeDisplayName = shape.DisplayName, Deprecations = scope.Deprecations, RootId = shape.RootId, Derived = ParseDerived(name, shape, world), CascadeMaxSteps = maxSteps, Constraints = shape.Constraints, Reads = ReadsOf(name, shape, world, access), Parts = world.Parts, Warnings = world.Warnings };
            }
            return new Outcome<IReadOnlyDictionary<string, LoadedDefinition>>.Ok(result);
        }
        catch (YamlLoadException e)
        {
            return Outcome<IReadOnlyDictionary<string, LoadedDefinition>>.Fail(e.Code, e.Message);
        }
        finally
        {
            _scope = previous;
        }
    }

    private static Dictionary<DescriptionKey, string> DescriptionsOf(string type, Shape shape)
    {
        var result = new Dictionary<DescriptionKey, string>();
        if (shape.TypeText is { } typeText) result[new DescriptionKey(type)] = typeText;
        foreach (var (state, text) in shape.StateTexts) result[new DescriptionKey(type, state)] = text;
        foreach (var ((state, action), text) in shape.MoveTexts) result[new DescriptionKey(type, state, action)] = text;
        return result;
    }

    // A root list of roles (sets expanded); null when the key is absent.
    private static List<string>? RoleList(YMap top, string key, RoleMap roles) =>
        Opt(top, key) is { } node ? [.. roles.Expand(Names(node, key))] : null;

    private static DefinitionReads ReadsOf(string type, Shape shape, World world, RoleAccess access) => new(
        new Dictionary<string, IReadOnlyDictionary<string, StageContext>>(StringComparer.Ordinal) { [type] = shape.Stages }, world.LinkKinds, [.. world.Parts.Parts.Keys],
        access, shape.FileScope is { } part ? new Dictionary<string, string>(StringComparer.Ordinal) { [type] = part } : null, world.Displays, world.Parts.Label);

    // One engine for all types: every action carries its type (and a type-prefixed name), so same-named states do not collide.
    public Outcome<CombinedDefinition> LoadCombined(string yaml)
    {
        var loaded = Load(yaml);
        if (!loaded.IsOk) return Outcome<CombinedDefinition>.Fail(loaded.Violation!);
        var types = loaded.Value!;
        if (types.Count == 0) return Outcome<CombinedDefinition>.Fail("invalid-value", "types: needs at least one type.");
        var actions = types.SelectMany(t => t.Value.Actions.Select(a => a with { Name = $"{t.Key}:{a.Name}", Type = t.Key })).ToList();
        var initials = types.ToDictionary(t => t.Key, t => t.Value.Machine.Initial, StringComparer.Ordinal);
        var terminal = types.ToDictionary(t => t.Key, t => (IReadOnlyList<string>)[.. t.Value.Terminal ?? []], StringComparer.Ordinal);
        var rootIds = types.Where(t => t.Value.RootId is not null).ToDictionary(t => t.Key, t => t.Value.RootId!, StringComparer.Ordinal);
        var derived = types.Where(t => t.Value.Derived is { Count: > 0 }).ToDictionary(t => t.Key, t => t.Value.Derived!, StringComparer.Ordinal);
        var constraints = new ConstraintSet(types.Where(t => t.Value.Constraints is { Count: > 0 }).ToDictionary(t => t.Key, t => t.Value.Constraints!, StringComparer.Ordinal), OutputSchema.Failures);
        var first = types.Values.First();
        var descriptions = types.SelectMany(t => t.Value.Descriptions).ToDictionary(d => d.Key.Action is null ? d.Key : d.Key with { Action = $"{d.Key.Type}:{d.Key.Action}" }, d => d.Value);
        var displayNames = types.Where(t => t.Value.TypeDisplayName is not null).ToDictionary(t => t.Key, t => t.Value.TypeDisplayName!, StringComparer.Ordinal);
        var reads = new DefinitionReads(
            types.ToDictionary(t => t.Key, t => t.Value.Reads!.Stages[t.Key], StringComparer.Ordinal), first.Reads!.Links, first.Reads.Fields,
            first.Reads.Access, types.Where(t => t.Value.Reads!.FileScopePart(t.Key) is not null).ToDictionary(t => t.Key, t => t.Value.Reads!.FileScopePart(t.Key)!, StringComparer.Ordinal),
            first.Reads.Displays, first.Reads.Label);
        var combined = new CombinedDefinition(actions, initials, first.Registry, terminal, rootIds, derived, first.CascadeMaxSteps, constraints, reads, first.Parts, first.Warnings) { Deprecations = first.Deprecations, Id = first.Id, Descriptions = descriptions, TypeDisplayNames = displayNames };
        // A rule added in a newer package: the first break fails the load with the rule's id, version and fix.
        var broken = options.Rules.SelectMany(r => r.Check(combined).Take(1).Select(b => DefinitionRules.Violation(r.Rule, b.Path, b.Detail))).FirstOrDefault();
        Outcome<CombinedDefinition> result = broken is null ? new Outcome<CombinedDefinition>.Ok(combined) : Outcome<CombinedDefinition>.Fail(broken);
        return result;
    }

    // Everything one type contributes before lowering: its states and every action, with templates, `all` and state output resolved.
    private sealed record Shape(string Initial, List<string> Names, List<string> Terminal, List<(string State, string Trigger, string Path, YMap Body)> Resolved)
    {
        public List<(string Name, string Path)> MissingExcepts { get; init; } = [];
        // `description:` texts: the type's, each state's, and each lowered move's by (state, action name); the last is filled by Lower.
        public string? TypeText { get; init; }
        public string? DisplayName { get; init; }
        public Dictionary<string, string> StateTexts { get; } = [];
        public Dictionary<(string State, string Action), string> MoveTexts { get; } = [];
        // `create:` and `root:` (set when the type can be created), and the states flagged `satisfies-dependencies` / `satisfies-siblings`.
        public RootIdRule? RootId { get; init; }
        // `id-format`: the id template of children of this type filed under a parent (see IdFormat); null = <parent>.<key> or <parent>.<n>.
        public string? IdFormat { get; init; }
        public List<string> SatisfiesDependencies { get; init; } = [];
        public List<string> SatisfiesSiblings { get; init; } = [];
        public YNode? DerivedNode { get; init; }
        // `file-scope: <part>`: items of the type carry file globs in that part; checked once the parts are known.
        public YNode? FileScopeNode { get; init; }
        public string? FileScope { get; set; }
        // `holds:` under the type, as written; lowered into Constraints once the document's parts are known.
        public YNode? HoldsNode { get; init; }
        // `parts:` under the type: refinements of root parts, combined with them by allOf for items of this type.
        public YNode? PartsNode { get; init; }
        public string PartsPath { get; init; } = "";
        public string HoldsPath { get; init; } = "";
        public List<Constraint> Constraints { get; } = [];
        public Dictionary<string, StageContext> Stages { get; init; } = [];
        // Every part name a `context:` lists, with its path.
        public List<(string Path, string Part)> ContextNames { get; init; } = [];

        public StateSets Sets => new(Names, Terminal, SatisfiesDependencies, SatisfiesSiblings);

        // A `fire` effect reaches a state through its `roles: system` action for the trigger (no `when`).
        public bool HasRoute(string state, string trigger) => Resolved.Any(r => r.State == state && r.Trigger == trigger && IsRoute(r.Body));
    }

    // The state sets a selector class names, for one type.
    private sealed record StateSets(List<string> Names, List<string> Terminal, List<string> Dependencies, List<string> Siblings)
    {
        public List<string> Class(string cls) => cls switch
        {
            "terminal" => Terminal,
            "non-terminal" => [.. Names.Where(n => !Terminal.Contains(n))],
            "satisfies-dependencies" => Dependencies,
            _ => Siblings,
        };
    }

    // The whole document: every type, the role graph and the declared parts. Warnings: load lints that do not refuse the document.
    private sealed record World(Dictionary<string, Shape> Shapes, RoleMap Roles, Dictionary<string, List<string>> PathSets, PartSet Parts, List<Violation> Warnings)
    {
        // How each part reads as text (PartDisplay). Two section or list parts sharing a title refuse the document.
        public IReadOnlyList<PartDisplay> Displays { get; } = DisplaysOf(Parts);

        private static IReadOnlyList<PartDisplay> DisplaysOf(PartSet parts)
        {
            var shown = PartLayout.Of(parts).Displays();
            return shown.IsOk ? shown.Value! : throw YamlLoadException.At(shown.Violation!.Code, Join("parts", shown.Violation.Target ?? ""), shown.Violation.Message);
        }

        // Declared `links:` kinds (and inverses), filled by ApplyLinks before any action is lowered.
        public List<string> LinkNames { get; } = [];
        public List<LinkKind> LinkKinds { get; } = [];
    }

    private sealed record RoleMap(Dictionary<string, List<string>> Sets, List<string> All, HashSet<string> Claimers)
    {
        public HashSet<string> Expand(IEnumerable<string> names, HashSet<string>? seen = null)
        {
            seen ??= [];
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                if (!seen.Add(name)) continue;
                if (name == "everyone") result.UnionWith(All);
                else if (name == "claimers") result.UnionWith(Claimers);
                else if (Sets.TryGetValue(name, out var members)) result.UnionWith(Expand(members, seen));
                else result.Add(name);
            }
            return result;
        }

        // Sets and the role list come first so shapes can expand sets; the claimers need the shapes and are filled after.
        public static RoleMap Of(YNode? roles, YNode? sets) => new(
            sets is YMap sm ? sm.Items.ToDictionary(kv => kv.Key, kv => kv.Value is YSeq q ? q.Items.OfType<YScalar>().Select(x => x.Text).ToList() : kv.Value is YScalar x1 ? [x1.Text] : [], StringComparer.Ordinal) : [],
            roles is YSeq rs ? rs.Items.OfType<YScalar>().Select(x => x.Text).ToList() : [],
            []);

        public void FillClaimers(IEnumerable<Shape> shapes)
        {
            foreach (var shape in shapes)
                foreach (var r in shape.Resolved.Where(r => Takes(r.Body)))
                    Claimers.UnionWith(Expand(RoleNames(r.Body)));
        }
    }

    private static List<string> RoleNames(YMap body) => body.Items.GetValueOrDefault("roles") switch
    {
        YScalar s => [s.Text],
        YSeq q => q.Items.OfType<YScalar>().Select(x => x.Text).ToList(),
        _ => [],
    };

    // A `fire` route: a system action entered by a trigger. An `on:` action is entered by its event, never by a trigger.
    private static bool IsRoute(YMap body) => RoleNames(body).Contains("system") && !body.Items.ContainsKey("when") && !body.Items.ContainsKey("on");

    private static List<string> OnNames(YMap body) => body.Items.GetValueOrDefault("on") switch
    {
        YScalar s => [s.Text],
        YSeq q => q.Items.OfType<YScalar>().Select(x => x.Text).ToList(),
        _ => [],
    };

    private static string? ToOf(YMap body) => body.Items.TryGetValue("to", out var to) && to is YScalar { Text.Length: > 0 } s ? s.Text : null;

    // `cascade: {max-steps: N}`: most steps one submit may cause (default 50, N >= 1).
    private static int CascadeSteps(YNode? node)
    {
        if (node is null) return Cascade.DefaultMaxSteps;
        var m = Map(node, "cascade", "max-steps");
        if (Opt(m, "max-steps") is not { } n) return Cascade.DefaultMaxSteps;
        var steps = Int(n, "cascade.max-steps");
        return steps >= 1 ? steps : throw YamlLoadException.At("invalid-value", "cascade.max-steps", "expected 1 or more");
    }

    // `path-sets: {name: [glob...]}`: named globs for scope-within / scope-outside (a guard may name several sets: their union). Each set needs one or more non-blank patterns.
    private static Dictionary<string, List<string>> PathSets(YNode? node)
    {
        var sets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (node is null) return sets;
        foreach (var (name, value) in AsMap(node, "path-sets").Items)
        {
            var path = Join("path-sets", name);
            var globs = Names(value, path);
            if (globs.Count == 0 || globs.Any(string.IsNullOrWhiteSpace))
                throw YamlLoadException.At("invalid-value", path, "needs one or more non-blank patterns");
            sets[name] = globs;
        }
        return sets;
    }

    private static string? ParseIdFormat(YMap type, string path)
    {
        if (Opt(type, "id-format") is not { } node) return null;
        var fp = Join(path, "id-format");
        var format = Str(node, fp);
        return IdFormat.Problem(format) is { } problem ? throw YamlLoadException.At("invalid-value", fp, problem) : format;
    }

    // Root `parts:` (name -> JSON Schema 2020-12 plus the aw- vocabulary), `label` and each type's `parts:` refinements.
    // A system field is never a part. A refinement names a declared part and uses draft keywords only: it refines, never redefines.
    private static PartSet PartsOf(YMap top, Dictionary<string, Shape> shapes, List<Violation> warnings)
    {
        var parts = new Dictionary<string, PartDefinition>(StringComparer.Ordinal);
        if (Opt(top, "parts") is { } node)
            foreach (var (name, body) in AsMap(node, "parts").Items)
            {
                var path = Join("parts", name);
                if (SystemParts.Names.Contains(name))
                    throw YamlLoadException.At("invalid-value", path, $"'{name}' is a system field the engine writes; it cannot be a part");
                var schema = SchemaMap(body, path);
                if (PartSchemas.Problem(schema) is { } bad) throw YamlLoadException.At("invalid-value", path, bad);
                Unanchored(schema, path, warnings);
                parts[name] = new PartDefinition(name, schema);
            }
        string? label = null;
        if (Opt(top, "label") is { } labelNode)
        {
            label = Str(labelNode, "label");
            if (!parts.TryGetValue(label, out var labelPart)) throw Undeclared("label", label);
            if (labelPart.Schema.GetValueOrDefault("type") as string != "string")
                throw YamlLoadException.At("invalid-value", "label", $"the label part '{label}' must be {{type: string}}");
        }
        var refinements = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>>(StringComparer.Ordinal);
        foreach (var (type, shape) in shapes.Where(sh => sh.Value.PartsNode is not null))
        {
            var byPart = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
            foreach (var (name, body) in AsMap(shape.PartsNode!, shape.PartsPath).Items)
            {
                var path = Join(shape.PartsPath, name);
                if (!parts.ContainsKey(name)) throw Undeclared(path, name);
                var schema = SchemaMap(body, path);
                if (OutputSchema.Lint(schema) is { } bad) throw YamlLoadException.At("invalid-value", path, bad);
                Unanchored(schema, path, warnings);
                byPart[name] = schema;
            }
            refinements[type] = byPart;
        }
        return new PartSet(parts, refinements, label, PartSchemas.Validate);
    }

    private static IReadOnlyDictionary<string, object?> SchemaMap(YNode body, string path) =>
        YamlTree.ToValue(body) as IReadOnlyDictionary<string, object?> ?? throw YamlLoadException.At("invalid-value", path, "expected a JSON Schema mapping");

    private static YamlLoadException Undeclared(string path, string name) =>
        YamlLoadException.At("undeclared-part", path, $"'{name}' is not a declared part; declare it under parts:");

    // Every field a command of the definition writes is a declared part: a command's facet requirements, and a literal `set-field` name.
    // Output and effect writes are checked where they are lowered; what an agent's output adds at run time is checked by the planner.
    private static void CheckWrites(LoadedDefinition compiled, World world)
    {
        foreach (var action in compiled.Actions)
            foreach (var call in new[] { action.If, action.Before, action.Do, action.After }.SelectMany(l => l ?? []).SelectMany(Nested))
            {
                if (compiled.Registry.Find(call.Name) is not Outcome<CommandSpec>.Ok { Value: { Effect: Effect.Writes } spec }) continue;
                var names = (spec.Requires ?? []).Select(r => r.Key).ToList();
                if (call.Name == SetFieldCommand && call.Inputs?.GetValueOrDefault("name") is string field && !field.StartsWith('$')) names.Add(field);
                if (names.Contains(SystemParts.CreatedAt))
                    throw YamlLoadException.At("invalid-value", action.Name, $"'{call.Name}' writes '{SystemParts.CreatedAt}', a system field the engine stamps; a workflow cannot write it");
                foreach (var name in names.Where(n => !SystemParts.Names.Contains(n) && !world.Parts.Declares(n)))
                    throw YamlLoadException.At("undeclared-part", action.Name, $"'{call.Name}' writes '{name}', which is not a declared part; declare it under parts:");
            }
    }

    private const string SetFieldCommand = "set-field";

    private static IEnumerable<CommandCall> Nested(CommandCall call) => call.If is { } inner ? [call, .. Nested(inner)] : [call];

    // The type mapping. Keys of earlier root-item formats fail with a pointer to `create:`.
    private static YMap TypeMap(YNode body, string path)
    {
        body = RenameKeys(HistoryContext.Create, body, path);
        if (body is YMap m)
        {
            if (History.FirstRemoved(HistoryContext.Create, m.Items.Keys) is var (createKey, createMessage))
                throw YamlLoadException.At("unsupported", Join(path, createKey), createMessage);
            if (m.Items.ContainsKey("facets"))
                throw YamlLoadException.At("unsupported", Join(path, "facets"), FacetsRemoved);
        }
        return Map(body, path, TypeKeys);
    }

    private Shape ShapeOf(YMap type, string path, IReadOnlyDictionary<string, YNode> templates, RoleMap roleMap)
    {
        var initial = Str(Req(type, "initial", path), Join(path, "initial"));
        var statesPath = Join(path, "states");
        var states = AsMap(Req(type, "states", path), statesPath).Items;
        if (states.ContainsKey("all"))
            throw YamlLoadException.At("unsupported", Join(statesPath, "all"), "removed: an action present in many states is 'shared: [{in: <state selector>, actions: {...}}]' under the type");
        var names = states.Keys.ToList();
        if (names.Contains("return"))
            throw YamlLoadException.At("invalid-value", Join(statesPath, "return"), "'return' is reserved: it is the target of 'to: return'");
        foreach (var reserved in names.Where(StateClasses.Contains))
            throw YamlLoadException.At("invalid-value", Join(statesPath, reserved), $"'{reserved}' is reserved: it is a state selector class");
        var sharedEntries = Opt(type, "shared") is { } sharedList ? SharedEntries(sharedList, Join(path, "shared")) : [];

        // A state's own actions decide whether it is terminal: none of them leaves the state.
        var own = new Dictionary<string, List<(string Trigger, string Path, YMap Body)>>(StringComparer.Ordinal);
        foreach (var state in names)
        {
            own[state] = [];
            foreach (var (trigger, node) in Actions(states[state], Join(statesPath, state)))
            {
                var actionPath = Join(Join(statesPath, state), trigger);
                var body = Resolve(trigger, node, actionPath, templates);
                if (ToOf(body) == "origin" && !names.Contains("origin"))
                    throw YamlLoadException.At("unsupported", Join(actionPath, "to"), "renamed to 'return'");
                own[state].Add((trigger, actionPath, body));
            }
        }
        var terminal = names.Where(s => !own[s].Any(a => ToOf(a.Body) is { } to && to != s)).ToList();
        // `satisfies-dependencies` / `satisfies-siblings` are plain state data: `deps-satisfied` reads the first.
        var satisfiesDeps = new List<string>();
        var satisfiesSiblings = new List<string>();
        var stages = new Dictionary<string, StageContext>(StringComparer.Ordinal);
        var contextNames = new List<(string Path, string Part)>();
        var stateTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var state in names)
        {
            var sm = StateMap(states[state], Join(statesPath, state));
            var sp = Join(statesPath, state);
            stages[state] = StageOf(sm, sp, contextNames);
            if (OptText(sm, "description", sp) is { } stateText) stateTexts[state] = stateText;
            if (Opt(sm, "satisfies-dependencies") is { } sd && Bool(sd, Join(sp, "satisfies-dependencies"))) satisfiesDeps.Add(state);
            if (Opt(sm, "satisfies-siblings") is { } ss && Bool(ss, Join(sp, "satisfies-siblings"))) satisfiesSiblings.Add(state);
            if (Opt(sm, "as") is { } asNode) CheckStateAs(asNode, Join(sp, "as"));
        }

        var sets = new StateSets(names, terminal, satisfiesDeps, satisfiesSiblings);
        var sharedActions = SharedActionsByState(sharedEntries, sets, templates);
        var resolved = new List<(string State, string Trigger, string Path, YMap Body)>();
        foreach (var state in names)
        {
            var merged = new Dictionary<string, (YMap Body, string Path, bool Own)>(StringComparer.Ordinal);
            foreach (var (k, (sharedBody, sharedPath)) in sharedActions[state]) merged[k] = (sharedBody, sharedPath, false);
            foreach (var a in own[state]) merged[a.Trigger] = (a.Body, a.Path, true);
            var inherited = Opt(StateMap(states[state], Join(statesPath, state)), "output");
            foreach (var (trigger, (declared, actionPath, isOwn)) in merged)
            {
                var body = declared;
                // A state's output is inherited by its own non-claim actions; an action's own output replaces it whole.
                // An action that comes from a shared `actions` entry takes none.
                // A release gives the item back and takes `{}` in every state (ReleaseGuard), so it inherits no stage output.
                var take = trigger == ReleaseTrigger ? null : inherited;
                if (isOwn && take is not null && !body.Items.ContainsKey("output") && !body.Items.ContainsKey("lease") && !body.Items.ContainsKey("on"))
                    body = new YMap(new Dictionary<string, YNode>(body.Items) { ["output"] = take });
                resolved.Add((state, trigger, actionPath, body));
            }
        }
        var missingExcepts = new List<(string Name, string Path)>();
        if (sharedEntries.Count > 0)
            resolved = ApplyShared(sharedEntries, sets, resolved, roleMap, missingExcepts);
        var rootId = AddCreate(type, path, initial, names, resolved);
        var shape = new Shape(initial, names, terminal, resolved) { RootId = rootId, IdFormat = ParseIdFormat(type, path), SatisfiesDependencies = satisfiesDeps, SatisfiesSiblings = satisfiesSiblings, DerivedNode = Opt(type, "derived"), FileScopeNode = Opt(type, "file-scope"), MissingExcepts = missingExcepts, TypeText = OptText(type, "description", path), DisplayName = OptText(type, "display", path), HoldsNode = Opt(type, "holds"), HoldsPath = Join(path, "holds"), PartsNode = Opt(type, "parts"), PartsPath = Join(path, "parts"), Stages = stages, ContextNames = contextNames };
        foreach (var (state, text) in stateTexts) shape.StateTexts[state] = text;
        return shape;
    }

    // State `as: {<role>: {context: {...}}}`: a per-role view of the state. Checked here; its context is read by StageOf.
    private static void CheckStateAs(YNode node, string path)
    {
        foreach (var (role, spec) in AsMap(node, path).Items)
            Map(spec, Join(path, role), "context");
    }

    // `context: {parts, parent}` of a state, each a part name or a list of them, with the per-role replacements of `as:`.
    private static StageContext StageOf(YMap state, string path, List<(string Path, string Part)> named)
    {
        var byRole = new Dictionary<string, StageContext>(StringComparer.Ordinal);
        if (Opt(state, "as") is { } asNode)
            foreach (var (role, spec) in AsMap(asNode, Join(path, "as")).Items)
                if (Opt(Map(spec, Join(path, $"as.{role}"), "context"), "context") is { } roleContext)
                    byRole[role] = Context(roleContext, Join(path, $"as.{role}.context"), null, named);
        return Opt(state, "context") is { } own ? Context(own, Join(path, "context"), byRole, named) : new StageContext([], [], byRole);
    }

    // `context: {parts, parent}`: part names, checked against the declared parts once those are known (ContextNames).
    private static StageContext Context(YNode node, string path, IReadOnlyDictionary<string, StageContext>? byRole, List<(string Path, string Part)> named)
    {
        var m = Map(node, path, "parts", "parent", "sections");
        if (m.Items.ContainsKey("sections"))
            throw YamlLoadException.At("unsupported", Join(path, "sections"), "renamed: 'context: {parts: [<part>...]}' names the parts a stage reads, by part name");
        List<string> NamesAt(string key)
        {
            if (Opt(m, key) is not { } n) return [];
            var list = Names(n, Join(path, key));
            named.AddRange(list.Select(x => (Join(path, key), x)));
            return list;
        }
        return new StageContext(NamesAt("parts"), NamesAt("parent"), byRole is { Count: > 0 } ? byRole : null);
    }

    // `create: {roles, output, if?, do?}` under the type: a root item is made by the `create` event, as an action from the pseudo state
    // `@new` into `initial`. `root: {id-prefix, id-width}` gives the ids. No `create:` means no root item of this type.
    private static RootIdRule? AddCreate(YMap type, string path, string initial, List<string> names, List<(string State, string Trigger, string Path, YMap Body)> resolved)
    {
        if (Opt(type, "create") is not { } createNode) return null;
        var cp = Join(path, "create");
        var c = Map(createNode, cp, "roles", "output", "if", "do");
        if (!c.Items.ContainsKey("roles")) throw YamlLoadException.At("missing-key", cp, "missing key 'roles'");
        if (!names.Contains(initial)) throw YamlLoadException.At("unknown-state", Join(path, "initial"), $"unknown state '{initial}'");
        if (Opt(type, "root") is not { } rootNode)
            throw YamlLoadException.At("missing-key", path, "'create:' needs 'root: {id-prefix, id-width}' for the ids of new items");
        var rp = Join(path, "root");
        var root = Map(rootNode, rp, "id-prefix", "id-width");
        var width = Opt(root, "id-width") is { } w ? Int(w, Join(rp, "id-width")) : 1;
        if (width < 1) throw YamlLoadException.At("invalid-value", Join(rp, "id-width"), "expected 1 or more");
        var body = new YMap(new Dictionary<string, YNode>(c.Items) { ["to"] = Scalar(initial) });
        resolved.Add((WorkflowEvents.NewState, WorkflowEvents.Create, cp, body));
        return new RootIdRule(Str(Req(root, "id-prefix", rp), Join(rp, "id-prefix")), width);
    }

    private static readonly string[] SharedFor = ["moves", "leaving", "actions"];
    private static readonly string[] SharedForKeys = [.. ProductYamlKeywords.SharedFor];

    // `shared: [...]` entries, checked: each has `in` + `actions` (an action defined once, present in every selected state) or `for`
    // (a guard/step added to the matching actions); never both. The two forms may share one list.
    private static List<(YMap Entry, string Path, bool Defines)> SharedEntries(YNode node, string path)
    {
        var result = new List<(YMap, string, bool)>();
        var entries = Seq(node, path);
        for (var i = 0; i < entries.Count; i++)
        {
            var ep = $"{path}[{i}]";
            var e = Map(entries[i], ep, ["in", "actions", .. SharedForKeys]);
            var defines = e.Items.ContainsKey("actions");
            if (defines)
            {
                foreach (var bad in SharedForKeys.Where(e.Items.ContainsKey))
                    throw YamlLoadException.At("invalid-value", Join(ep, bad), "an entry has either 'actions' or 'for': this key belongs to the 'for' form");
                if (!e.Items.ContainsKey("in")) throw YamlLoadException.At("missing-key", ep, "an entry with 'actions' needs 'in': the states that get them");
            }
            else if (!e.Items.ContainsKey("for")) throw YamlLoadException.At("missing-key", ep, "an entry needs 'actions' (with 'in') or 'for'");
            result.Add((e, ep, defines));
        }
        return result;
    }

    // `shared: [{in: <selector>, actions: {<name>: <body>}}]`: the action exists once and is present in every selected state.
    // An entry that names an action which is also a root `actions:` template merges into it, as `uses` does: `if` is ANDed (template
    // first), `do` and `effects` are appended (template first), any other key in the entry replaces the template's. A name with no
    // template just defines the action. A state's own action of the same name wins whole; two entries giving one state the same name
    // are `duplicate-name`. Which states are terminal comes from the states' own actions only, so shared actions never change it.
    private static Dictionary<string, Dictionary<string, (YMap Body, string Path)>> SharedActionsByState(
        List<(YMap Entry, string Path, bool Defines)> entries, StateSets sets, IReadOnlyDictionary<string, YNode> templates)
    {
        var byState = sets.Names.ToDictionary(n => n, _ => new Dictionary<string, (YMap, string)>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var (e, ep, _) in entries.Where(x => x.Defines))
        {
            var states = Selector(e.Items["in"], Join(ep, "in"), [sets]);
            var actionsPath = Join(ep, "actions");
            foreach (var (name, node) in AsMap(e.Items["actions"], actionsPath).Items)
            {
                var body = Resolve(name, node, Join(actionsPath, name), templates);
                foreach (var state in states)
                    if (!byState[state].TryAdd(name, (body, Join(actionsPath, name))))
                        throw YamlLoadException.At("duplicate-name", Join(actionsPath, name), $"state '{state}' already gets a shared action '{name}'");
            }
        }
        return byState;
    }

    // A state set: a state name, a list, a class word (`terminal`, `non-terminal`, `satisfies-dependencies`, `satisfies-siblings`) or
    // {class: <word>}; a list may mix names and class words. A class is read from the flags of every type in `sets` and united, so
    // for a child guard it is the child type's flags, for an effect the target types'. Class words are reserved state names.
    private static List<string> Selector(YNode node, string path, IReadOnlyList<StateSets> sets)
    {
        var result = new List<string>();
        void AddClass(string cls, string at)
        {
            if (!StateClasses.Contains(cls)) throw YamlLoadException.At("invalid-value", at, $"unknown state class '{cls}': expected {string.Join(", ", StateClasses)}");
            foreach (var s in sets.SelectMany(x => x.Class(cls))) if (!result.Contains(s)) result.Add(s);
        }
        if (node is YMap m)
        {
            if (m.Items.Count != 1 || !m.Items.ContainsKey("class")) throw YamlLoadException.At("invalid-value", path, "expected {class: <word>}");
            AddClass(Str(m.Items["class"], Join(path, "class")), Join(path, "class"));
            return result;
        }
        foreach (var name in Names(node, path))
        {
            if (StateClasses.Contains(name)) { AddClass(name, path); continue; }
            if (!sets.Any(x => x.Names.Contains(name))) throw YamlLoadException.At("unknown-state", path, $"unknown state '{name}'");
            if (!result.Contains(name)) result.Add(name);
        }
        return result;
    }

    // `shared: [{in, for, roles, except, if, do}]` at type level: expands at load to plain `if`/`do` on each matching action.
    // The `actions` form (see SharedActionsByState) is expanded first, so a `for` entry also reaches the actions it defines.
    //   in      state selector (default: every state)
    //   for     moves (action has `to`) | leaving (`to` names another state, or return) | actions (every non-side action)
    //   roles   only actions whose every role is listed (role sets and `everyone` are expanded on both sides; `claimers` is refused);
    //           a mixed-role action is left alone. There is no per-action override: skip an action with `except`.
    //   except  action names to skip: a trigger (`pause`) or `state/trigger`
    // Order on a matching action: shared `if` entries before the action's own; shared `do` steps after the action's own.
    // A bare step already on the action is not added twice. Entries apply in file order.
    private static List<(string State, string Trigger, string Path, YMap Body)> ApplyShared(
        List<(YMap Entry, string Path, bool Defines)> entries, StateSets sets, List<(string State, string Trigger, string Path, YMap Body)> resolved, RoleMap roleMap,
        List<(string Name, string Path)> missingExcepts)
    {
        var result = resolved;
        var names = sets.Names;
        foreach (var (e, ep, _) in entries.Where(x => !x.Defines))
        {
            var kind = Str(Req(e, "for", ep), Join(ep, "for"));
            if (!SharedFor.Contains(kind)) throw YamlLoadException.At("invalid-value", Join(ep, "for"), $"expected one of {string.Join(", ", SharedFor)}");
            if (!e.Items.ContainsKey("if") && !e.Items.ContainsKey("do")) throw YamlLoadException.At("missing-key", ep, "a shared entry needs if or do");
            var states = Opt(e, "in") is { } inNode ? Selector(inNode, Join(ep, "in"), [sets]) : names.ToList();
            var except = Opt(e, "except") is { } ex ? Names(ex, Join(ep, "except")) : [];
            // A name this type lacks is skipped here; Load refuses it only when no type and no root template has it.
            foreach (var name in except.Where(n => !result.Any(r => r.Trigger == n || $"{r.State}/{r.Trigger}" == n)))
                missingExcepts.Add((name, Join(ep, "except")));
            var roles = Opt(e, "roles") is { } rn ? ExpandShared(Names(rn, Join(ep, "roles")), roleMap, Join(ep, "roles")) : null;
            var ifs = Opt(e, "if") is { } ifn ? IfMaps(ifn, Join(ep, "if")) : [];
            var dos = Opt(e, "do") is { } don ? Seq(don, Join(ep, "do")) : [];
            result = [.. result.Select(r => Matches(r) ? (r.State, r.Trigger, r.Path, Compose(r.Body)) : r)];

            bool Matches((string State, string Trigger, string Path, YMap Body) r)
            {
                if (!states.Contains(r.State) || except.Contains(r.Trigger) || except.Contains($"{r.State}/{r.Trigger}") || IsSide(r.Body)) return false;
                var to = ToOf(r.Body);
                if (kind == "moves" && to is null) return false;
                if (kind == "leaving" && (to is null || to == r.State)) return false;
                if (roles is not null)
                {
                    var own = roleMap.Expand(RoleNames(r.Body));
                    if (own.Count == 0 || !own.IsSubsetOf(roles)) return false;
                }
                return true;
            }

            YMap Compose(YMap body)
            {
                var items = new Dictionary<string, YNode>(body.Items);
                if (ifs.Count > 0)
                    items["if"] = new YSeq([.. ifs, .. body.Items.TryGetValue("if", out var own) ? IfMaps(own, "if") : []]);
                if (dos.Count > 0)
                {
                    var existing = body.Items.TryGetValue("do", out var d) ? Seq(d, "do").ToList() : [];
                    var present = existing.OfType<YScalar>().Select(x => x.Text).ToHashSet(StringComparer.Ordinal);
                    items["do"] = new YSeq([.. existing, .. dos.Where(x => x is not YScalar sx || !present.Contains(sx.Text))]);
                }
                return new YMap(items);
            }
        }
        return result;
    }

    // A shared entry's `roles` with sets expanded. `claimers` depends on the finished shapes, so it cannot be used here.
    private static HashSet<string> ExpandShared(List<string> names, RoleMap roleMap, string path)
    {
        if (names.Contains("claimers"))
            throw YamlLoadException.At("unsupported", path, "'claimers' is not known while 'shared' expands: list the roles or a role set");
        return roleMap.Expand(names);
    }

    // Command names a `do:` list calls (tolerant: malformed entries are reported later, by HookCalls).
    private static IEnumerable<string> DoNames(YMap body) =>
        body.Items.GetValueOrDefault("do") is YSeq q
            ? q.Items.Select(e => e switch { YScalar s => s.Text, YMap m when m.Items.GetValueOrDefault("command") is YScalar c => c.Text, _ => "" })
            : [];

    // The claim: the `lease` key (lease-free guard + lease-take) or an explicit lease-take step.
    private static bool Takes(YMap body) => body.Items.ContainsKey("lease") || DoNames(body).Contains("lease-take");

    private static bool Releases(YMap body) => DoNames(body).Contains("lease-release");

    private static bool HasGuard(YMap body, string guard) =>
        body.Items.GetValueOrDefault("if") is { } node && IfMaps(node, "if").Cast<YMap>().Any(m => m.Items.ContainsKey(guard));

    private static bool IsSide(YMap body) => body.Items.GetValueOrDefault("side") is YScalar { Text: "true" };

    // Load-time lease rules, errors. A claim state is one a lease-take action enters (or runs in place in).
    //  lease-leak: a claim state needs an action that leaves it and runs lease-release.
    //  missing-holder-guard: a claimer-role action that leaves a claim state needs the `lease-claimed-by` or `lease-free` guard.
    // lease-leak is also satisfied by an `on: lease-expired` action that leaves the state: an expired lease no longer blocks anyone,
    // so the exit needs no release.
    private static void CheckLeases(string typeName, Shape shape, World world)
    {
        var resolved = shape.Resolved;
        var claimStates = resolved.Where(r => Takes(r.Body))
            .Select(r => ToOf(r.Body) is { } to and not "return" ? to : r.State).ToHashSet(StringComparer.Ordinal);
        static bool Leaves(YMap b, string state) => ToOf(b) is { } to && to != state;
        foreach (var state in shape.Names.Where(claimStates.Contains))
        {
            if (!resolved.Any(r => r.State == state && !IsSide(r.Body) && Leaves(r.Body, state) && (Releases(r.Body) || OnNames(r.Body).Contains(WorkflowEvents.LeaseExpired))))
                throw YamlLoadException.At("lease-leak", Join(Join(Join("types", typeName), "states"), state),
                    $"state '{state}' is entered by lease-take but no action leaving it runs lease-release or is 'on: lease-expired'");
        }
        foreach (var (_, _, claimPath, claim) in resolved.Where(r => Takes(r.Body) && Releases(r.Body)))
            throw YamlLoadException.At("invalid-value", claimPath, "an action cannot take and release the lease: exclude it from the shared entry that adds 'lease-release' ('except:' or 'roles:')");
        foreach (var (state, _, path, body) in resolved)
        {
            if (!claimStates.Contains(state) || IsSide(body) || Takes(body) || !Leaves(body, state)) continue;
            if (!world.Roles.Expand(RoleNames(body)).Overlaps(world.Roles.Claimers)) continue;
            // `lease-free` also refuses a foreign live lease, so a move guarded by it cannot take over another actor's claim.
            if (!HasGuard(body, "lease-claimed-by") && !HasGuard(body, "lease-free"))
                throw YamlLoadException.At("missing-holder-guard", path,
                    $"a claimer role can leave claim state '{state}' here: add 'if: {{lease-claimed-by: true}}'");
        }
    }

    private YMap Lower(string typeName, Shape shape, World world, YNode? roleSets, bool handlesEffects)
    {
        var (initial, names, terminal, resolved) = shape;
        var initials = world.Shapes.ToDictionary(kv => kv.Key, kv => kv.Value.Initial, StringComparer.Ordinal);

        // States with a `to: return` action: only they may be entered with `return-to`.
        var returnCapable = resolved.Where(r => ToOf(r.Body) == "return").Select(r => r.State).ToHashSet(StringComparer.Ordinal);
        // A stale return-to must not outlive the state it was set for, so any other move out clears it.
        var usesReturnTo = resolved.Any(r => r.Body.Items.ContainsKey("return-to"));
        foreach (var r in resolved.Where(r => r.Body.Items.ContainsKey("return-to")))
        {
            var rp = Join(r.Path, "return-to");
            var target = Str(r.Body.Items["return-to"], rp);
            if (!names.Contains(target)) throw YamlLoadException.At("unknown-state", rp, $"unknown state '{target}'");
            var enters = ToOf(r.Body);
            if (enters is null || !returnCapable.Contains(enters))
                throw YamlLoadException.At("invalid-value", rp, "return-to needs a 'to' state that has a 'to: return' action");
            if (enters == r.State)
                throw YamlLoadException.At("invalid-value", rp, "a self loop is not an entry, so it cannot set return-to");
        }
        var moves = new List<YNode>();
        var actions = new List<YNode>();
        foreach (var (state, trigger, actionPath, body) in resolved)
        {
            var movesBefore = moves.Count;
            var actionsBefore = actions.Count;
            Lower(typeName, state, trigger, body, actionPath, new Rules(usesReturnTo, returnCapable), defaultLease, initials, world, moves, actions);
            if (OptText(body, "description", actionPath) is { } text)
            {
                foreach (var move in moves.Skip(movesBefore))
                    shape.MoveTexts[(state, StateMachineLowering.NameOf(TextOf(move, "trigger"), TextOf(move, "from"), TextOf(move, "to")))] = text;
                foreach (var action in actions.Skip(actionsBefore))
                    shape.MoveTexts[(state, TextOf(action, "name"))] = text;
            }
        }
        if (handlesEffects)
            foreach (var state in names)
                actions.Add(Obj(
                    ("name", Scalar($"{state}/effect")),
                    ("from", Scalar(state)),
                    ("on", Obj(("event", Scalar(EffectCommands.EventName)))),
                    ("roles", new YSeq([Scalar("system")])),
                    ("do", new YSeq([ApplyEffect()]))));

        var top = new Dictionary<string, YNode>(StringComparer.Ordinal)
        {
            ["initial"] = Scalar(initial),
            ["states"] = new YSeq([.. names.Concat(resolved.Any(r => r.State == WorkflowEvents.NewState) ? [WorkflowEvents.NewState] : []).Select(Scalar)]),
            ["terminal"] = new YSeq([.. terminal.Select(Scalar)]),
            ["moves"] = new YSeq(moves),
            ["actions"] = new YSeq(actions),
        };
        // `claimers` is a set the compiler cannot see: it is filled from the finished shapes, so it is handed over here.
        var sets = roleSets is YMap given ? new Dictionary<string, YNode>(given.Items, StringComparer.Ordinal) : [];
        if (world.Roles.Claimers.Count > 0 && !sets.ContainsKey("claimers")) sets["claimers"] = new YSeq([.. world.Roles.Claimers.Order(StringComparer.Ordinal).Select(Scalar)]);
        if (sets.Count > 0) top["role-sets"] = new YMap(sets);
        return new YMap(top);
    }

    private static string TextOf(YNode node, string key) => ((YScalar)((YMap)node).Items[key]).Text;

    private static YMap ApplyEffect() => Call("apply-effect",
        ("set", Scalar("$set")), ("record", Scalar("$record")), ("ref", Scalar("$ref")));

    // `true` = the configured default; otherwise ISO 8601 time (PT2H, PT30M, PT1H30M). Lowered to whole seconds for lease-take.
    private static string LeaseDuration(YNode node, string path, string defaultLease)
    {
        if (node is YScalar { Plain: true, Text: "true" }) return defaultLease;
        var text = Str(node, path);
        var m = IsoDuration.Match(text);
        if (!m.Success || text == "PT")
            throw YamlLoadException.At("invalid-value", path, "expected true or an ISO 8601 time like PT2H");
        long Part(int g) => m.Groups[g].Success ? long.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
        var seconds = Part(1) * 3600 + Part(2) * 60 + Part(3);
        return seconds > 0 && seconds <= int.MaxValue
            ? $"{seconds.ToString(CultureInfo.InvariantCulture)}s"
            : throw YamlLoadException.At("invalid-value", path, "lease must be a positive time");
    }

    // Output keys lowered: schema (a file under schemaRoot -> output-valid guard on the effective schema, write-parts for the bound
    // properties), bind, resolves (resolve-activities), activities, ids, children, review, link-targets. Keys of earlier formats fail
    // with a pointer to the replacement; any other key fails with `unsupported`. A failed schema only makes the action unavailable.
    private void OutputCalls(YNode node, string path, string type, IReadOnlyDictionary<string, string> initials, World world, List<YNode> guards, List<YNode> writes)
    {
        var map = AsMap(RenameKeys(HistoryContext.Output, node, path), path);
        if (History.FirstRemoved(HistoryContext.Output, map.Items.Keys) is var (outputKey, outputMessage))
            throw YamlLoadException.At("unsupported", Join(path, outputKey), outputMessage);
        if (map.Items.ContainsKey("bind") && !map.Items.ContainsKey("schema"))
            throw YamlLoadException.At("invalid-value", Join(path, "bind"), "bind needs a schema: it names properties of the move schema");
        ReviewCalls(map, path, initials, world, guards, writes);
        LinkTargetCalls(map, path, world, guards);
        foreach (var (key, value) in map.Items)
        {
            var kp = Join(path, key);
            if (!OutputKeys.Contains(key)) throw YamlLoadException.At("unsupported", kp, "output key not lowered yet");
            switch (key)
            {
                case "schema":
                    var (effective, binds) = Bind(ReadSchema(Str(value, kp), kp), Opt(map, "bind"), Join(path, "bind"), kp, type, world);
                    guards.Add(Call("output-valid", ("output", Scalar("$output")), ("schema", ConstraintYaml.ToNode(effective))));
                    if (binds.Count > 0) writes.Add(Call(OutputWriteCommands.WritePartsCommand, ("output", Scalar("$output")), ("binds", new YSeq(binds))));
                    break;
                case "bind":
                    break; // lowered with the schema
                case "resolves":
                    ResolveCalls(value, kp, writes);
                    break;
                case "activities":
                    writes.Add(Call("record-activities", ("output", Scalar("$output")), ("kinds", Scalars(value, kp))));
                    break;
                case "ids":
                    foreach (var name in Names(value, kp)) guards.Add(Call("ids-are-children", ("output", Scalar("$output")), ("name", Scalar(name))));
                    break;
                case "children":
                    writes.AddRange(ChildrenCalls(value, kp, initials, world));
                    break;
                case ReviewKey or "link-targets":
                    break; // lowered above
            }
        }
    }

    // `children: {<property>: {types: [<type>...], bind?: {<entry property>: <part> | {part?, mode?}}}}`: each entry of output.<property>
    // is filed under the item as a child of one of the types. An entry property named after a part with aw-mint or aw-key goes through
    // that part's writer in its default mode, as does each one `bind` names; any other property is copied as given.
    // `require: [<type>...]` (a subset of `types`) needs an open child of each. `revise:` is gone: a filed child changes through its own move.
    private static IEnumerable<YNode> ChildrenCalls(YNode node, string path, IReadOnlyDictionary<string, string> initials, World world)
    {
        var calls = new List<YNode>();
        foreach (var (property, spec) in AsMap(node, path).Items)
        {
            var pp = Join(path, property);
            if (AsMap(spec, pp).Items.ContainsKey("revise"))
                throw YamlLoadException.At("unsupported", Join(pp, "revise"), "removed: a filed child changes through its own move (a revise template on the child's type), not through the parent's output");
            var m = Map(spec, pp, "types", "bind", "require");
            var tp = Join(pp, "types");
            var childTypes = Names(Req(m, "types", pp), tp);
            if (childTypes.Count == 0) throw YamlLoadException.At("invalid-value", tp, "expected one or more item types");
            foreach (var t in childTypes)
                if (!initials.ContainsKey(t)) throw YamlLoadException.At("unknown-type", tp, $"unknown type '{t}'");
            var inputs = new List<(string, YNode)>
            {
                ("output", Scalar("$output")), ("property", Scalar(property)), ("types", new YSeq([.. childTypes.Select(Scalar)])),
                ("initials", new YMap(childTypes.Distinct().ToDictionary(t => t, t => (YNode)Scalar(initials[t])))),
            };
            if (Opt(m, "require") is { } rq)
            {
                var rp = Join(pp, "require");
                var required = Names(rq, rp);
                foreach (var t in required.Where(t => !childTypes.Contains(t)))
                    throw YamlLoadException.At("invalid-value", rp, $"'{t}' is not one of the child types: {string.Join(", ", childTypes)}");
                if (required.Count > 0)
                {
                    inputs.Add(("require", new YSeq([.. required.Select(Scalar)])));
                    inputs.Add(("terminals", new YMap(required.Distinct().ToDictionary(t => t, t => (YNode)new YSeq([.. world.Shapes[t].Terminal.Select(Scalar)])))));
                }
            }
            var formats = FormatsOf(childTypes, world);
            if (formats.Items.Count > 0)
            {
                inputs.Add(("formats", formats));
                inputs.Add(("links", new YSeq([.. new[] { "depends-on" }.Concat(world.LinkNames).Distinct().Select(Scalar)])));
            }
            var binds = ChildBinds(Opt(m, "bind"), Join(pp, "bind"), world);
            if (binds.Count > 0) inputs.Add(("binds", new YSeq(binds)));
            calls.Add(Call("file-children", [.. inputs]));
        }
        return calls;
    }

    private static List<YNode> ChildBinds(YNode? bindNode, string bindPath, World world)
    {
        var chosen = new Dictionary<string, (string Part, string Mode, string At)>(StringComparer.Ordinal);
        foreach (var (name, def) in world.Parts.Parts)
            if (def.Mint is not null || def.Key is not null || def.Link is not null)
                chosen[name] = (name, PartEdit.DefaultMode, bindPath);
        if (bindNode is not null)
            foreach (var (property, value) in AsMap(bindNode, bindPath).Items)
            {
                var bp = Join(bindPath, property);
                if (value is YScalar) chosen[property] = (Str(value, bp), PartEdit.DefaultMode, bp);
                else
                {
                    var m = Map(value, bp, "part", "mode");
                    chosen[property] = (Opt(m, "part") is { } pn ? Str(pn, Join(bp, "part")) : property,
                        Opt(m, "mode") is { } mn ? Str(mn, Join(bp, "mode")) : PartEdit.DefaultMode, bp);
                }
            }
        var binds = new List<YNode>();
        foreach (var (property, (part, mode, at)) in chosen)
        {
            if (SystemParts.Names.Contains(part))
                throw YamlLoadException.At("invalid-value", at, $"'{part}' is a system field the engine writes; a child entry cannot bind it");
            if (!world.Parts.Parts.TryGetValue(part, out var def)) throw Undeclared(at, part);
            if (def.Link is not null && !world.Parts.Declares(Relations.Key))
                throw YamlLoadException.At("undeclared-part", at, $"part '{part}' is stored as links; declare the '{Relations.Key}' part under parts:");
            binds.Add(BindEntry(property, part, mode, def, at));
        }
        return binds;
    }

    // One write-parts / file-children bind: how `property` writes `part` in `mode`.
    private static YMap BindEntry(string property, string part, string mode, PartDefinition def, string at)
    {
        if (!def.Edit.Modes.TryGetValue(mode, out var op))
            throw YamlLoadException.At("invalid-value", at, $"part '{part}' has no edit mode '{mode}'; its aw-edit offers: {string.Join(", ", def.Edit.Modes.Keys)}");
        if (op.Name != PartOperator.Set && !def.IsArray)
            throw YamlLoadException.At("invalid-value", at, $"mode '{mode}' of part '{part}' is '{op.Name}', which needs an array part");
        var entry = new List<(string, YNode)> { ("property", Scalar(property)), ("part", Scalar(part)), ("mode", Scalar(mode)), ("op", Scalar(op.Name)) };
        if (op.UpsertBy is { } by) entry.Add(("by", Scalar(by)));
        if (op.Existing) entry.Add(("existing", Scalar("true")));
        if (def.Key is { } key) entry.Add(("key", Scalar(key.Property)));
        if (def.Mint is { } mint)
        {
            var mi = new List<(string, YNode)> { ("key", Scalar(mint.Key)), ("prefix", new YScalar(mint.Prefix, false)) };
            if (mint.Shorthand is { } sh) mi.Add(("shorthand", Scalar(sh)));
            entry.Add(("mint", Obj([.. mi])));
        }
        if (def.Link is { } link) entry.Add(("link", Scalar(link.Kind)));
        return Obj([.. entry]);
    }

    // The `id-format` of each of these types that has one: type -> template.
    private static YMap FormatsOf(IEnumerable<string> types, World world) =>
        new(types.Where(t => world.Shapes[t].IdFormat is not null).Distinct().ToDictionary(t => t, t => (YNode)Scalar(world.Shapes[t].IdFormat!), StringComparer.Ordinal));

    // The move's binds and its effective schema. A top-level schema property named after a declared part writes that part with mode
    // replace; `bind: {<property>: <part> | {part?, mode?} | null}` sets an alias and/or a mode, or (null) leaves a part-named property
    // as move data. Every other property is move data. The effective schema wraps each bound property as
    // allOf: [author fragment, the part's input schema for the mode]; output-valid, the move contract and submit errors use it.
    private static (IReadOnlyDictionary<string, object?> Effective, List<YNode> Binds) Bind(
        IReadOnlyDictionary<string, object?> schema, YNode? bindNode, string bindPath, string schemaPath, string type, World world)
    {
        if (schema.GetValueOrDefault("additionalProperties") is not false)
            throw YamlLoadException.At("invalid-value", schemaPath, "a move schema must set \"additionalProperties\": false, so a property it does not name is refused rather than dropped");
        var properties = schema.GetValueOrDefault("properties") as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();
        var chosen = new Dictionary<string, (string Part, string Mode)?>(StringComparer.Ordinal);
        if (bindNode is not null)
            foreach (var (property, value) in AsMap(bindNode, bindPath).Items)
            {
                var bp = Join(bindPath, property);
                if (!properties.ContainsKey(property)) throw YamlLoadException.At("invalid-value", bp, $"'{property}' is not a property of the move schema");
                if (value is YScalar { Plain: true } n && YamlTree.ToValue(n) is null) chosen[property] = null;
                else if (value is YScalar) chosen[property] = (Str(value, bp), PartEdit.DefaultMode);
                else
                {
                    var m = Map(value, bp, "part", "mode");
                    chosen[property] = (Opt(m, "part") is { } pn ? Str(pn, Join(bp, "part")) : property,
                        Opt(m, "mode") is { } mn ? Str(mn, Join(bp, "mode")) : PartEdit.DefaultMode);
                }
            }
        var effective = new Dictionary<string, object?>(properties, StringComparer.Ordinal);
        var binds = new List<YNode>();
        var boundBy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (property, fragment) in properties)
        {
            string part, mode, at;
            if (chosen.TryGetValue(property, out var pick))
            {
                if (pick is null) continue;
                (part, mode, at) = (pick.Value.Part, pick.Value.Mode, Join(bindPath, property));
            }
            else if (world.Parts.Declares(property)) (part, mode, at) = (property, PartEdit.DefaultMode, Join(schemaPath, property));
            else continue;
            if (SystemParts.Names.Contains(part))
                throw YamlLoadException.At("invalid-value", at, $"'{part}' is a system field the engine writes; a move cannot bind it");
            if (!world.Parts.Parts.TryGetValue(part, out var def)) throw Undeclared(at, part);
            var entry = BindEntry(property, part, mode, def, at);
            if (boundBy.TryGetValue(part, out var other))
                throw YamlLoadException.At("invalid-value", at, $"'{other}' and '{property}' both bind part '{part}'; one property writes a part");
            boundBy[part] = property;
            if (def.Link is not null && !world.Parts.Declares(Relations.Key))
                throw YamlLoadException.At("undeclared-part", at, $"part '{part}' is stored as links; declare the '{Relations.Key}' part under parts:");
            effective[property] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["allOf"] = new List<object?> { fragment, world.Parts.Input(type, def, def.Edit.Modes[mode]) } };
            binds.Add(entry);
        }
        return (new Dictionary<string, object?>(schema, StringComparer.Ordinal) { ["properties"] = effective }, binds);
    }

    // `review: {covers?, of?: item | parent, findings: activity-records | {child-items: <type>}}`: the action submits a review.
    // `covers` names an array part with aw-key: the review's met/unmet must cover its keys on the item (or, `of: parent`, its parent),
    // and the `holds` entries naming that part, and its aw-key/aw-unique rules, must hold there first. `activity-records` stores the
    // findings on the review activity; `{child-items: <type>}` files each finding as a child of that type.
    private static void ReviewCalls(YMap output, string path, IReadOnlyDictionary<string, string> initials, World world, List<YNode> guards, List<YNode> writes)
    {
        if (Opt(output, ReviewKey) is not { } node) return;
        var rp = Join(path, ReviewKey);
        var m = Map(node, rp, "covers", "of", "findings");
        var of = Opt(m, "of") is { } ofNode ? Str(ofNode, Join(rp, "of")) : "item";
        if (of is not ("item" or "parent")) throw YamlLoadException.At("invalid-value", Join(rp, "of"), "expected item or parent");
        var fp = Join(rp, "findings");
        var findings = Req(m, "findings", rp);
        var inputs = new List<(string Key, YNode Value)> { ("output", Scalar("$output")) };
        if (findings is YScalar)
        {
            var form = Str(findings, fp);
            if (form == "child-items") throw YamlLoadException.At("invalid-value", fp, "name the finding type: findings: {child-items: <type>}");
            if (form != "activity-records") throw YamlLoadException.At("invalid-value", fp, "expected activity-records or {child-items: <type>}");
            inputs.Add(("mode", Scalar(form)));
        }
        else
        {
            var fm = Map(findings, fp, "child-items");
            var type = Str(Req(fm, "child-items", fp), Join(fp, "child-items"));
            if (!initials.TryGetValue(type, out var initial)) throw YamlLoadException.At("unknown-type", Join(fp, "child-items"), $"unknown type '{type}'");
            inputs.Add(("mode", Scalar("child-items")));
            inputs.Add(("type", Scalar(type)));
            inputs.Add(("initials", Obj((type, Scalar(initial)))));
            if (FormatsOf([type], world) is { Items.Count: > 0 } findingFormat) inputs.Add(("formats", findingFormat));
        }
        if (Opt(m, "covers") is { } coversNode)
        {
            var cp = Join(rp, "covers");
            var covers = Str(coversNode, cp);
            if (!world.Parts.Parts.TryGetValue(covers, out var part)) throw Undeclared(cp, covers);
            if (!part.IsArray || part.Key is null)
                throw YamlLoadException.At("invalid-value", cp, $"the covered part '{covers}' must be an array part with aw-key: a review cites its entries by key");
            inputs.Add(("covers", Scalar(covers)));
            inputs.Add(("key", Scalar(part.Key.Property)));
            inputs.Add(("of", Scalar(of)));
            var owned = world.Shapes
                .Select(kv => (kv.Key, Node: new YSeq([.. kv.Value.Constraints.Where(c => Mentions(c, covers)).Select(c => ConstraintYaml.ToNode(Constraints.ToTree(c)))])))
                .Where(t => t.Node.Items.Count > 0)
                .Select(t => (t.Key, (YNode)t.Node)).ToArray();
            if (owned.Length > 0) inputs.Add(("criteria-constraints", Obj(owned)));
        }
        else if (of != "item") throw YamlLoadException.At("invalid-value", Join(rp, "of"), "of needs covers: it names whose entries the review covers");
        guards.Add(Call("review-valid", [.. inputs.Where(i => i.Key is "output" or "mode" or "covers" or "key" or "of" or "criteria-constraints")]));
        writes.Add(Call("record-review", [.. inputs.Where(i => i.Key is not ("of" or "criteria-constraints" or "covers" or "key"))]));
    }

    // A constraint on the part: a holds entry that names it, or a rule on the part or one of its entry properties.
    private static bool Mentions(Constraint c, string part) =>
        c.Predicate == Predicates.Holds
            ? (c.Arg as IReadOnlyDictionary<string, object?>)?.GetValueOrDefault("parts") is IReadOnlyDictionary<string, object?> parts && parts.ContainsKey(part)
            : c.Facet.Split('.')[0] == part;

    // `link-targets: {same-parent?, satisfiable?}`: only with `children`. The links named by the new children must point at siblings
    // (children of the submitting item, or entries of the same submit); `satisfiable` also refuses a target in a terminal state
    // that does not satisfy dependencies. Applies to `depends-on` and every declared link kind.
    private static void LinkTargetCalls(YMap output, string path, World world, List<YNode> guards)
    {
        if (Opt(output, "link-targets") is not { } node) return;
        var lp = Join(path, "link-targets");
        if (Opt(output, "children") is not { } children) throw YamlLoadException.At("invalid-value", lp, "link-targets needs children");
        var m = Map(node, lp, "same-parent", "satisfiable");
        var sameParent = Opt(m, "same-parent") is { } sp && Bool(sp, Join(lp, "same-parent"));
        var satisfiable = Opt(m, "satisfiable") is { } sa && Bool(sa, Join(lp, "satisfiable"));
        if (!sameParent && !satisfiable) return;
        var blocked = new YMap(world.Shapes
            .Select(kv => (kv.Key, States: kv.Value.Terminal.Where(t => !kv.Value.SatisfiesDependencies.Contains(t)).ToList()))
            .Where(x => x.States.Count > 0)
            .ToDictionary(x => x.Key, x => (YNode)new YSeq([.. x.States.Select(Scalar)]), StringComparer.Ordinal));
        foreach (var property in AsMap(children, Join(path, "children")).Items.Keys)
            guards.Add(Call("link-targets-valid", ("output", Scalar("$output")), ("property", Scalar(property)),
                ("links", new YSeq([.. new[] { "depends-on" }.Concat(world.LinkNames).Distinct().Select(Scalar)])),
                ("same-parent", Scalar(sameParent ? "true" : "false")), ("satisfiable", Scalar(satisfiable ? "true" : "false")), ("blocked", blocked)));
    }

    // `resolves`: a kind, `{kind, cite: each}`, or a list of either. A bare kind resolves every open record of it; `cite: each` kinds are
    // resolved together by one `resolve-cited`, so the submit's `resolved` list may name records of any of them.
    private static void ResolveCalls(YNode node, string path, List<YNode> writes)
    {
        var entries = node is YSeq q ? q.Items : [node];
        var bare = new List<string>();
        var cited = new List<string>();
        for (var i = 0; i < entries.Count; i++)
        {
            var ep = node is YSeq ? $"{path}[{i}]" : path;
            string kind;
            var cite = false;
            if (entries[i] is YMap)
            {
                var m = Map(entries[i], ep, "kind", "cite");
                kind = Str(Req(m, "kind", ep), Join(ep, "kind"));
                if (Opt(m, "cite") is { } cn)
                {
                    if (Str(cn, Join(ep, "cite")) != "each") throw YamlLoadException.At("invalid-value", Join(ep, "cite"), "expected each");
                    cite = true;
                }
            }
            else kind = Str(entries[i], ep);
            if (bare.Contains(kind) || cited.Contains(kind)) throw YamlLoadException.At("invalid-value", ep, $"kind '{kind}' is listed twice");
            (cite ? cited : bare).Add(kind);
        }
        // One step per facet write: steps of an action all read the same snapshot, so two activity writes would overwrite each other.
        if (cited.Count == 0)
        {
            foreach (var kind in bare) writes.Add(Call("resolve-activities", ("kind", Scalar(kind))));
            return;
        }
        writes.Add(Call("resolve-cited", ("output", Scalar("$output")), ("kinds", new YSeq([.. cited.Select(Scalar)])), ("also", new YSeq([.. bare.Select(Scalar)]))));
    }

    private IReadOnlyDictionary<string, object?> ReadSchema(string relative, string path)
    {
        if (schemaRoot is null) throw YamlLoadException.At("unsupported", path, "a schema file needs a schemaRoot");
        var root = Path.GetFullPath(schemaRoot);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw YamlLoadException.At("invalid-value", path, "schema path leaves the schema root");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(full));
            // Same check the runtime makes, so validate-workflow rejects a schema the server would refuse on every submit.
            if (ToObject(doc.RootElement) is not IReadOnlyDictionary<string, object?> schema)
                throw YamlLoadException.At("invalid-value", path, $"schema '{relative}' must be a JSON object");
            if (OutputSchema.Lint(schema) is { } problem)
                throw YamlLoadException.At("invalid-value", path, $"schema '{relative}' is not usable: {problem}");
            return schema;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            throw YamlLoadException.At("invalid-value", path, $"cannot read schema '{relative}': {e.Message}");
        }
    }

    private static object? ToObject(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => ToObject(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => e.EnumerateArray().Select(ToObject).ToList(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => e.TryGetInt64(out var n) ? n : e.GetDouble(),
        _ => null,
    };

    // `when: {field: value}`: the submit's output field must equal the value.
    private static YNode WhenCall(YNode node, string path)
    {
        var items = AsMap(node, path).Items;
        if (items.Count != 1) throw YamlLoadException.At("invalid-value", path, "expected exactly one output field");
        var (field, value) = items.Single();
        if (field == "lease") throw YamlLoadException.At("unsupported", Join(path, field), "removed: lease expiry is an action with 'on: lease-expired'");
        if (value is not YScalar) throw YamlLoadException.At("invalid-value", Join(path, field), "expected a plain value");
        return Call("compare", ("left", Scalar($"$output.{field}")), ("op", Scalar("==")), ("right", value));
    }

    // A catalog command name, or {command, with, as}. `as` names the run-bag key that receives the command's result, so a later step reads it as "$name".
    // `with` values pass through as inputs; "{...}" placeholders are not lowered here. A catalog command (IExpandsPlaceholders) expands them at run time.
    // A value using {output.<key>} gets the submitted output as an extra `output` input for that.
    // part-has / part-add / part-set get what the named part's declaration says; the scope commands get the type's file-scope part.
    // `fire: <trigger>` is allowed on `after` entries only (allowFire): the command's stdout is then submitted as that trigger on the same item.
    private List<YNode> HookCalls(YNode? node, string path, string type, World world, bool allowFire = false)
    {
        var calls = new List<YNode>();
        if (node is null) return calls;
        foreach (var (entry, i) in Seq(node, path).Select((e, i) => (e, i)))
        {
            var ep = $"{path}[{i}]";
            if (entry is YScalar) { calls.Add(Call(RenameValue(HistoryContext.CommandName, Str(entry, ep), ep))); continue; }
            var m = Map(entry, ep, "command", "with", "as", "fire");
            if (!allowFire && m.Items.ContainsKey("fire"))
                throw FireRefusal("unsupported", Join(ep, "fire"), "fire is only valid on an after step");
            var command = RenameValue(HistoryContext.CommandName, Str(Req(m, "command", ep), Join(ep, "command")), Join(ep, "command"));
            string? bagKey = null;
            if (Opt(m, "as") is { } asNode)
            {
                bagKey = Str(asNode, Join(ep, "as"));
                if (!BagKey.IsMatch(bagKey) || ReservedBagKeys.Contains(bagKey))
                    throw YamlLoadException.At("invalid-value", Join(ep, "as"), $"'{bagKey}' is not a usable name: lowercase letters, digits and '-', not one of {string.Join(", ", ReservedBagKeys)}");
            }
            var inputs = new List<(string Key, YNode Value)>();
            var needsOutput = false;
            if (Opt(m, "with") is { } with)
                foreach (var (key, value) in AsMap(with, Join(ep, "with")).Items)
                {
                    var vp = Join(Join(ep, "with"), key);
                    if (value is not YScalar v) throw YamlLoadException.At("invalid-value", vp, "expected a plain value");
                    if (v.Text.Contains('{'))
                    {
                        if (!_extra.OfType<IExpandsPlaceholders>().Any(x => x.Expands(command)))
                            throw YamlLoadException.At("invalid-value", vp, $"placeholders are only expanded for catalog commands; '{command}' is not one");
                        if (CatalogCommandSource.UnknownVariable(v.Text) is { } unknown)
                            throw YamlLoadException.At("invalid-value", vp, $"unknown placeholder '{{{unknown}}}'");
                        needsOutput |= CatalogCommandSource.UsesOutput(v.Text);
                    }
                    inputs.Add((key, value));
                }
            if (needsOutput && inputs.All(x => x.Key != "output")) inputs.Add(("output", Scalar("$output")));
            PartInputs(command, inputs, Join(ep, "with"), type, world);
            var call = Call(command, [.. inputs]);
            var props = new Dictionary<string, YNode>(call.Items, StringComparer.Ordinal);
            if (bagKey is not null) props["as"] = Scalar(bagKey);
            if (Opt(m, "fire") is { } fireNode) props["fire"] = Scalar(Str(fireNode, Join(ep, "fire")));
            calls.Add(props.Count == call.Items.Count ? call : new YMap(props));
        }
        return calls;
    }

    private static readonly string[] ScopeCommandNames = ["scope-allows", "scope-within", "scope-outside", "scope-offenders"];

    private static void PartInputs(string command, List<(string Key, YNode Value)> inputs, string path, string type, World world)
    {
        if (ScopeCommandNames.Contains(command) && inputs.All(x => x.Key != "part"))
        {
            inputs.Add(("part", Scalar(ScopePart(type, path, world))));
            return;
        }
        if (command == "paths-within")
        {
            PathSetInputs(inputs, path, world);
            return;
        }
        if (command is not ("part-has" or "part-add" or "part-set")) return;
        if (inputs.FirstOrDefault(x => x.Key == "part").Value is not YScalar { } named)
            throw YamlLoadException.At("missing-key", Join(path, "part"), $"'{command}' needs 'part': the name of a declared part");
        var name = named.Text;
        if (!world.Parts.Parts.TryGetValue(name, out var def)) throw Undeclared(Join(path, "part"), name);
        if (command == "part-has")
        {
            inputs.Add(("info", ConstraintYaml.ToNode(PartInfo(def))));
            return;
        }
        if (inputs.All(x => x.Key != "value")) throw YamlLoadException.At("missing-key", Join(path, "value"), $"'{command}' needs 'value'");
        if (def.Link is not null || (command == "part-add" && !def.IsArray))
            throw YamlLoadException.At("invalid-value", Join(path, "part"), $"'{command}' cannot write part '{name}': part-add needs an array part, and a link part is written by a move schema");
        inputs.Add(("bind", BindEntry(name, name, PartEdit.DefaultMode, def, Join(path, "part"))));
        if (command == "part-set" && world.Shapes.Values.Any(sh => sh.FileScope == name)) inputs.Add(("globs", Scalar("true")));
    }

    // paths-within: `set` names one or more declared path sets (comma-separated); `patterns` is their union, as scope-within resolves it.
    private static void PathSetInputs(List<(string Key, YNode Value)> inputs, string path, World world)
    {
        if (inputs.FirstOrDefault(x => x.Key == "set").Value is not YScalar named)
            throw YamlLoadException.At("missing-key", Join(path, "set"), "'paths-within' needs 'set': one or more path-set names, comma-separated");
        var setNames = named.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToList();
        if (setNames.Count == 0) throw YamlLoadException.At("invalid-value", Join(path, "set"), "expected one or more path-set names");
        var patterns = new List<string>();
        foreach (var setName in setNames)
        {
            if (!world.PathSets.TryGetValue(setName, out var setPatterns))
                throw YamlLoadException.At("unknown-path-set", Join(path, "set"), $"path set '{setName}' is not declared under path-sets");
            foreach (var pattern in setPatterns) if (!patterns.Contains(pattern)) patterns.Add(pattern);
        }
        inputs.RemoveAll(x => x.Key == "set");
        inputs.Add(("set", Scalar(string.Join(',', setNames))));
        inputs.Add(("patterns", new YSeq([.. patterns.Select(Scalar)])));
    }

    private static string ScopePart(string type, string path, World world) =>
        world.Shapes[type].FileScope
            ?? throw YamlLoadException.At("invalid-value", path, $"type '{type}' has no 'file-scope:' part, so it has no file scope to check");

    // A state mapping; a bare `done:` is an empty one. Keys of earlier formats are refused with a pointer.
    private static YMap StateMap(YNode state, string path)
    {
        if (state is YScalar { Text: "" }) return new YMap(new Dictionary<string, YNode>());
        state = RenameKeys(HistoryContext.State, state, path);
        if (state is YMap m)
            if (History.FirstRemoved(HistoryContext.State, m.Items.Keys) is var (stateKey, stateMessage))
                throw YamlLoadException.At("unsupported", Join(path, stateKey), stateMessage);
        return Map(state, path, StateKeys);
    }

    private static IReadOnlyDictionary<string, YNode> Actions(YNode state, string path) =>
        Opt(StateMap(state, path), "actions") is { } a
            ? AsMap(a, Join(path, "actions")).Items
            : new Dictionary<string, YNode>();

    private const string ReleaseTrigger = WorkflowTriggers.Release;

    // A release gives the item back; a verdict would invite fake review records, so its output is the empty object in every state.
    private static YMap ReleaseGuard() => Call("output-valid", ("output", Scalar("$output")), ("schema", ConstraintYaml.ToNode(
        new Dictionary<string, object?> { ["type"] = "object", ["additionalProperties"] = false })));

    // UsesReturnTo: some action sets `return-to`. ReturnCapable: states with a `to: return` action.
    private sealed record Rules(bool UsesReturnTo, HashSet<string> ReturnCapable);

    private void Lower(
        string typeName, string state, string trigger, YMap body, string path, Rules rules,
        string defaultLease, IReadOnlyDictionary<string, string> initials, World world, List<YNode> moves, List<YNode> actions, string suffix = "")
    {
        if (Opt(body, "as") is { } asNode)
        {
            LowerPerRole(typeName, state, trigger, body, asNode, path, rules, defaultLease, initials, world, moves, actions);
            return;
        }
        var isCreate = state == WorkflowEvents.NewState;
        var roles = Req(body, "roles", path) is YScalar s ? new YSeq([s]) : Req(body, "roles", path);
        // A side action acts in place: no move, no lease, no steps. `when-blocked` (store outage) has no meaning here.
        if (Opt(body, "side") is { } sideNode && Bool(sideNode, Join(path, "side")))
        {
            foreach (var bad in new[] { "to", "lease", "return-to", "do" }.Where(body.Items.ContainsKey))
                throw YamlLoadException.At("invalid-value", Join(path, bad), "a side action cannot declare this key");
            rules = rules with { UsesReturnTo = false };
        }
        var to = Opt(body, "to") is { } t ? Str(t, Join(path, "to")) : null;
        var isReturn = to == "return";
        var ifGuards = GuardCalls(Opt(body, "if"), Join(path, "if"), typeName, world);
        var guards = new List<YNode>();
        var from = Scalar(state);
        var claim = Opt(body, "lease") is { } leaseNode ? LeaseDuration(leaseNode, Join(path, "lease"), defaultLease) : null;
        // Author-placed steps (lease-release, unassign, assign, ...): run after every lowered step.
        var steps = HookCalls(Opt(body, "do"), Join(path, "do"), typeName, world);
        var returnTo = Opt(body, "return-to") is { } rt ? Str(rt, Join(path, "return-to")) : null;
        // A self loop is not an entry: it neither sets nor clears the stored return state.
        var clearReturnTo = rules.UsesReturnTo && to is not null && !isReturn && to != state && returnTo is null && !isCreate;
        if (Opt(body, "when") is { } when) guards.Add(WhenCall(when, Join(path, "when")));
        var events = Opt(body, "on") is not null ? OnNames(body) : null; // checked in Load by OnEvents
        var before = HookCalls(Opt(body, "before"), Join(path, "before"), typeName, world);
        var after = HookCalls(Opt(body, "after"), Join(path, "after"), typeName, world, allowFire: true);
        var written = new List<YNode>();
        if (trigger == ReleaseTrigger && events is null)
        {
            if (body.Items.ContainsKey("output"))
                throw YamlLoadException.At("release-output", Join(path, "output"), "release takes no output: it is always `{}`; remove 'output'");
            guards.Add(ReleaseGuard());
        }
        if (Opt(body, "output") is { } output) OutputCalls(output, Join(path, "output"), typeName, initials, world, guards, written);
        var effects = Opt(body, "effects") is { } fx ? EffectCalls(fx, Join(path, "effects"), typeName, world) : [];
        guards.AddRange(ifGuards);
        var route = IsRoute(body);
        if (events is null && !isCreate && to is not null && to != state && !isReturn && guards.Count == 0 && claim is null && steps.Count == 0 && !clearReturnTo && returnTo is null && written.Count == 0 && effects.Count == 0 && before.Count == 0 && after.Count == 0)
        {
            moves.Add(Obj(("trigger", Scalar(trigger)), ("from", from), ("to", Scalar(to)), ("roles", roles)));
            if (route) actions.Add(RouteAction(state, trigger, [Call("transition", ("to", Scalar(to)))], null, null, null));
            return;
        }
        // A guarded move becomes an action: `if` holds the guard, `do` holds the transition.
        var calls = new List<YNode>();
        if (isReturn) calls.Add(Call(LogCommands.Return));
        else if (to is not null) calls.Add(Call("transition", ("to", Scalar(to))));
        if (claim is not null)
        {
            // Another holder's live lease blocks the claim; an expired or own lease does not.
            guards.Insert(0, Call("lease-free", ("actor", Scalar("$actor"))));
            calls.Add(Call("lease-take", ("claimed-by", Scalar("$actor")), ("duration", Scalar(claim))));
        }
        calls.AddRange(written);
        calls.AddRange(effects);
        if (clearReturnTo) calls.Add(Call("set-field", ("name", Scalar(LogCommands.ReturnTo)), ("value", Scalar(""))));
        if (returnTo is not null) calls.Add(Call("set-field", ("name", Scalar(LogCommands.ReturnTo)), ("value", Scalar(returnTo))));
        calls.AddRange(steps);
        if (events is not null)
        {
            // One action per event. The lease-expired action first checks that the lease really is expired: the host's expiry scan
            // reaches every item with a lease expiry.
            foreach (var evt in events)
            {
                var own = evt == WorkflowEvents.LeaseExpired ? [Call("lease-expired"), .. guards] : guards;
                var name = events.Count == 1 ? $"{state}/{trigger}" : $"{state}/{trigger}@{evt}";
                actions.Add(ActionNode(name, from, Obj(("event", Scalar(evt))), roles, own, before, calls, after));
            }
            return;
        }
        // A root create is entered by the `create` event, not a submit.
        var submit = isCreate
            ? Obj(("event", Scalar(WorkflowEvents.Create)))
            : Obj(("event", Scalar("submit")), ("data", Obj(("trigger", Scalar(trigger)))));
        actions.Add(ActionNode($"{state}/{trigger}{suffix}", from, submit, roles, guards, before, calls, after));
        if (route) actions.Add(RouteAction(state, trigger, calls, guards, before, after));
    }

    // `as: {<role>: {lease: PT30M}}` on an action: the role's own lease time. Lowered to one action per overridden role, placed before
    // the base action, which keeps the other roles; the engine takes the first action whose roles and guards fit.
    // Only `lease` is overridden per role on an action.
    private void LowerPerRole(
        string typeName, string state, string trigger, YMap body, YNode asNode, string path, Rules rules,
        string defaultLease, IReadOnlyDictionary<string, string> initials, World world, List<YNode> moves, List<YNode> actions)
    {
        var ap = Join(path, "as");
        if (!body.Items.ContainsKey("lease"))
            throw YamlLoadException.At("invalid-value", ap, "'as' overrides the lease per role: the action needs 'lease:'");
        var all = world.Roles.Expand(RoleNames(body));
        var plain = new Dictionary<string, YNode>(body.Items);
        plain.Remove("as");
        var overridden = new List<string>();
        foreach (var (role, spec) in AsMap(asNode, ap).Items)
        {
            var rp = Join(ap, role);
            if (!all.Contains(role)) throw YamlLoadException.At("invalid-value", rp, $"role '{role}' is not one of this action's roles");
            var m = AsMap(spec, rp);
            foreach (var key in m.Items.Keys.Where(k => k != "lease"))
                throw YamlLoadException.At("unsupported", Join(rp, key), "an action's 'as' overrides only 'lease'");
            var variant = new Dictionary<string, YNode>(plain)
            {
                ["roles"] = new YSeq([Scalar(role)]),
                ["lease"] = Req(m, "lease", rp),
            };
            Lower(typeName, state, trigger, new YMap(variant), path, rules, defaultLease, initials, world, moves, actions, $"@{role}");
            overridden.Add(role);
        }
        var rest = all.Where(r => !overridden.Contains(r)).ToList();
        if (rest.Count == 0) return;
        plain["roles"] = new YSeq([.. rest.Select(Scalar)]);
        Lower(typeName, state, trigger, new YMap(plain), path, rules, defaultLease, initials, world, moves, actions);
    }

    private static YMap ActionNode(string name, YNode from, YNode on, YNode roles, List<YNode> guards, List<YNode> before, List<YNode> calls, List<YNode> after)
    {
        var props = new List<(string Key, YNode Value)> { ("name", Scalar(name)), ("from", from), ("on", on), ("roles", roles), ("do", new YSeq(calls)) };
        if (guards.Count > 0) props.Add(("if", new YSeq(guards)));
        if (before.Count > 0) props.Add(("before", new YSeq(before)));
        if (after.Count > 0) props.Add(("after", new YSeq(after)));
        return Obj([.. props]);
    }

    // `on:` is an event name or a list of them. The action must be able to run as the engine: roles include `system`, and it has no
    // submit data to read (no claim, output or submit-field condition).
    private static List<string> OnEvents(YNode node, string path, YMap body, string actionPath, World world)
    {
        var names = Names(node, path);
        if (names.Count == 0) throw YamlLoadException.At("invalid-value", path, "expected an event name or a list of them");
        foreach (var name in names.Where(n => !OnEventNames.Contains(n)))
            throw YamlLoadException.At("invalid-value", path, $"unknown event '{name}': expected one of {string.Join(", ", OnEventNames)}");
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Count)
            throw YamlLoadException.At("invalid-value", path, "an event is listed twice");
        if (!world.Roles.Expand(RoleNames(body)).Contains("system"))
            throw YamlLoadException.At("invalid-value", Join(actionPath, "roles"), "an 'on:' action is run by the engine: roles must include 'system'");
        foreach (var bad in new[] { "lease", "output", "when" }.Where(body.Items.ContainsKey))
            throw YamlLoadException.At("invalid-value", Join(actionPath, bad), "an 'on:' action has no submit data, so it cannot declare this key");
        return names;
    }

    // The same system action again, entered by an effect's `fire` instead of a submit: same guards, move and own effects,
    // then the effect's other fields and record. Gates therefore apply to effect-driven moves.
    private static YMap RouteAction(string state, string trigger, List<YNode> calls, List<YNode>? guards, List<YNode>? before, List<YNode>? after)
    {
        var props = new List<(string Key, YNode Value)>
        {
            ("name", Scalar($"{state}/{trigger}@effect")),
            ("from", Scalar(state)),
            ("on", Obj(("event", Scalar(EffectCommands.FireEventName)), ("data", Obj(("fire", Scalar(trigger)))))),
            ("roles", new YSeq([Scalar("system")])),
            ("do", new YSeq([.. calls, ApplyEffect()])),
        };
        if (guards is { Count: > 0 }) props.Add(("if", new YSeq(guards)));
        if (before is { Count: > 0 }) props.Add(("before", new YSeq(before)));
        if (after is { Count: > 0 }) props.Add(("after", new YSeq(after)));
        return Obj([.. props]);
    }

    private static bool UsesEffects(YNode node) => node switch
    {
        YMap m => m.Items.ContainsKey("effects") || m.Items.Values.Any(UsesEffects),
        YSeq q => q.Items.Any(UsesEffects),
        _ => false,
    };

    // One emit-effect call per effect entry; set/record values are JsonLogic evaluated at the source (see EffectCommands).
    // `states: {class: terminal|non-terminal}` lowers to the explicit state names of the selected types (union across types).
    // `fire: <trigger>` moves the target through its own action for that trigger (its guards and effects apply); every selected
    // state must have a `roles: system` action for the trigger, else load fails (`no-fire-route`). `set` cannot write `status`.
    private static List<YNode> EffectCalls(YNode node, string path, string typeName, World world)
    {
        string[] targets = ["self", "children", "siblings", "parent", "related"];
        if (node is not YSeq list) throw YamlLoadException.At("invalid-value", path, "expected a list of effects");
        var calls = new List<YNode>();
        for (var i = 0; i < list.Items.Count; i++)
        {
            var ep = Join(path, i.ToString(CultureInfo.InvariantCulture));
            var e = Map(list.Items[i], ep, EffectKeys);
            var target = Str(Req(e, "target", ep), Join(ep, "target"));
            if (!targets.Contains(target)) throw YamlLoadException.At("invalid-value", Join(ep, "target"), $"expected one of {string.Join(", ", targets)}");
            if (target == "related" && !e.Items.ContainsKey("relation")) throw YamlLoadException.At("missing-key", Join(ep, "relation"), "target related needs a relation");
            if (e.Items.ContainsKey("relation") && target != "related") throw YamlLoadException.At("invalid-value", Join(ep, "relation"), "relation is only valid with target related");
            if (!e.Items.ContainsKey("set") && !e.Items.ContainsKey("record") && !e.Items.ContainsKey("fire"))
                throw YamlLoadException.At("missing-key", ep, "an effect needs set, record or fire");
            if (e.Items.ContainsKey("fire") && target == "self") throw YamlLoadException.At("invalid-value", Join(ep, "fire"), "fire can't target self");

            var typeNames = e.Items.TryGetValue("types", out var tn) ? Names(tn, Join(ep, "types")) : [];
            foreach (var name in typeNames)
                if (!world.Shapes.ContainsKey(name)) throw YamlLoadException.At("unknown-type", Join(ep, "types"), $"unknown type '{name}'");
            var selected = target == "self" ? [typeName] : typeNames.Count > 0 ? typeNames : world.Shapes.Keys.ToList();
            var stateFilter = e.Items.TryGetValue("states", out var sn) ? StateSelector(sn, Join(ep, "states"), selected, world) : null;

            var inputs = new List<(string Key, YNode Value)>();
            foreach (var (key, value) in e.Items)
                inputs.Add(key switch
                {
                    "named" => (key, Scalar($"$output.{Str(value, Join(ep, "named"))}")),
                    "states" => (key, new YSeq([.. stateFilter!.Select(Scalar)])),
                    _ => (key, value),
                });
            if (e.Items.TryGetValue("set", out var set)) CheckSet(set, Join(ep, "set"), world);
            if (e.Items.TryGetValue("fire", out var fireNode))
            {
                var trigger = Str(fireNode, Join(ep, "fire"));
                foreach (var tname in selected)
                {
                    var shape = world.Shapes[tname];
                    foreach (var from in stateFilter is null ? shape.Names : shape.Names.Where(stateFilter.Contains))
                        if (!shape.HasRoute(from, trigger))
                            throw FireRefusal("no-fire-route", Join(ep, "fire"), $"type '{tname}' state '{from}' has no roles: system action '{trigger}'");
                }
            }
            // `output` is only wired when the effect reads it: an action without output has none to resolve.
            if (Mentions(e, "output")) inputs.Add(("output", Scalar("$output")));
            calls.Add(Call("emit-effect", [.. inputs]));
        }
        return calls;
    }

    private static YamlLoadException FireRefusal(string code, string path, string message) => YamlLoadException.At(code, path, message);

    // A `fire` after-step submits its trigger on the item once the move has landed, so the state the move lands in must have a
    // `roles: system` action for it (`no-fire-route`). A move that returns to an earlier state has no fixed landing state.
    private static void CheckAfterFire(Shape shape)
    {
        foreach (var (state, _, path, body) in shape.Resolved)
        {
            if (Opt(body, "after") is not YSeq steps) continue;
            for (var i = 0; i < steps.Items.Count; i++)
            {
                if (steps.Items[i] is not YMap step || !step.Items.TryGetValue("fire", out var fireNode)) continue;
                var fp = Join(Join(path, $"after[{i}]"), "fire");
                var trigger = Str(fireNode, fp);
                var landing = Opt(body, "to") is { } to ? Str(to, Join(path, "to")) : state;
                if (landing == "return") throw FireRefusal("unsupported", fp, "fire is not supported on a move that returns to an earlier state");
                if (!shape.HasRoute(landing, trigger))
                    throw FireRefusal("no-fire-route", fp, $"state '{landing}' has no roles: system action '{trigger}'");
            }
        }
    }

    // A state set read against the types it applies to (see Selector).
    private static List<string> StateSelector(YNode node, string path, List<string> selectedTypes, World world) =>
        Selector(node, path, [.. selectedTypes.Select(t => world.Shapes[t].Sets)]);

    // Only assignee, priority and declared parts can be set; literal values must match the declared type. A move is `fire`, not `status`.
    private static void CheckSet(YNode set, string path, World world)
    {
        if (set is not YMap m) throw YamlLoadException.At("invalid-value", path, "expected a mapping of field -> value");
        foreach (var (key, value) in m.Items)
        {
            var kp = Join(path, key);
            if (key == "status") throw YamlLoadException.At("invalid-value", kp, "set can't write status: use 'fire: <trigger>' to move the target");
            if (key is "assignee" or "priority")
            {
                if (key == "priority" && value is YScalar { Plain: true } p && !long.TryParse(p.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    throw YamlLoadException.At("invalid-value", kp, "priority must be a number");
            }
            else if (world.Parts.Declares(key))
            {
                // A literal is checked against the part schema now; a JsonLogic value is checked by the planner when it is written.
                if (value is YScalar && world.Parts.Check(null, key, YamlTree.ToValue(value)) is { } bad)
                    throw YamlLoadException.At("invalid-value", kp, bad.Message);
            }
            else throw YamlLoadException.At("undeclared-part", kp, $"'{key}' is not settable: use assignee, priority or a part declared under parts:");
            var invalid = JsonLogic.Validate(YamlTree.ToValue(value));
            if (invalid is not null) throw YamlLoadException.At("invalid-value", kp, invalid);
        }
    }

    // True when any scalar under the node names the root (`output`) or a path under it (`output.x`).
    private static bool Mentions(YNode node, string root) => node switch
    {
        YScalar s => s.Text == root || s.Text.StartsWith(root + ".", StringComparison.Ordinal),
        YMap m => m.Items.Values.Any(v => Mentions(v, root)),
        YSeq q => q.Items.Any(v => Mentions(v, root)),
        _ => false,
    };

    // One Reads call per guard; the engine ANDs them in order.
    private static List<YNode> GuardCalls(YNode? node, string path, string type, World world)
    {
        var calls = new List<YNode>();
        if (node is null) return calls;
        var maps = IfMaps(node, path);
        for (var i = 0; i < maps.Count; i++)
            foreach (var (name, arg) in ((YMap)RenameKeys(HistoryContext.Guard, maps[i], node is YSeq ? $"{path}[{i}]" : path)).Items)
            {
                var gp = Join(node is YSeq ? $"{path}[{i}]" : path, name);
                // `facet` is removed; it passes so its case can name what replaced it.
                if (!GuardNames.Contains(name) && name is not ("facet" or LinkGuardKey))
                    throw YamlLoadException.At("unsupported", gp, History.Message(HistoryContext.Guard, name) ?? "guard not lowered yet");
                switch (name)
                {
                    case "parent-in":
                        calls.Add(Call("parent-in", ("states", Scalars(arg, gp))));
                        break;
                    case "children":
                        calls.Add(ChildrenGuard(arg, gp, world));
                        break;
                    case "iterations":
                        calls.Add(Iterations(arg, gp));
                        break;
                    case "scope-within":
                    case "scope-outside":
                        // One or more set names: the patterns are the union, so a scope spanning two sets is inside when each glob is inside either.
                        var setNames = Names(arg, gp).Distinct(StringComparer.Ordinal).ToList();
                        if (setNames.Count == 0) throw YamlLoadException.At("invalid-value", gp, "expected one or more path-set names");
                        var patterns = new List<string>();
                        foreach (var setName in setNames)
                        {
                            if (!world.PathSets.TryGetValue(setName, out var setPatterns))
                                throw YamlLoadException.At("unknown-path-set", gp, $"path set '{setName}' is not declared under path-sets");
                            foreach (var pattern in setPatterns) if (!patterns.Contains(pattern)) patterns.Add(pattern);
                        }
                        calls.Add(Call(name, ("set", Scalar(string.Join(',', setNames))), ("patterns", new YSeq([.. patterns.Select(Scalar)])), ("part", Scalar(ScopePart(type, gp, world)))));
                        break;
                    case "facet":
                        throw YamlLoadException.At("unsupported", gp, "removed: 'holds: {<part>: <JSON Schema>}' checks the item's parts (scripts/convert-workflow.ps1 converts)");
                    case "holds":
                        // {<part>: <schema>}: each part is required and fits its schema, on the item as it stands. A failing one is `part-invalid`.
                        var heldParts = AsMap(arg, gp).Items;
                        var held = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["required"] = heldParts.Keys.Cast<object?>().ToList(),
                            ["properties"] = heldParts.ToDictionary(kv => kv.Key, kv => (object?)SchemaMap(kv.Value, Join(gp, kv.Key)), StringComparer.Ordinal),
                        };
                        var constraint = HoldsConstraint(held, gp, world, null, null, null);
                        calls.Add(Call("part-holds", ("constraints", new YSeq([ConstraintYaml.ToNode(Constraints.ToTree(constraint))]))));
                        break;
                    case "sections-present":
                        foreach (var section in Names(arg, gp))
                        {
                            var part = PartLayout.Find(world.Displays, section)?.Part.Name ?? throw Undeclared(gp, section);
                            calls.Add(Call("part-has", ("part", Scalar(part)), ("info", ConstraintYaml.ToNode(PartInfo(world.Parts.Parts[part])))));
                        }
                        break;
                    case "fields-present":
                        calls.Add(Call("output-requires", ("keys", Scalars(arg, gp)), ("output", Scalar("$output"))));
                        break;
                    case "lease-claimed-by":
                    case "lease-free":
                        if (!Bool(arg, gp)) throw YamlLoadException.At("invalid-value", gp, "expected true");
                        calls.Add(Call(name, ("actor", Scalar("$actor"))));
                        break;
                    case "no-unresolved":
                        foreach (var kind in Names(arg, gp)) calls.Add(Call("no-unresolved", ("kind", Scalar(kind))));
                        break;
                    case LinkGuardKey:
                        // Set by ApplyLinks: the call of a link's `if:` entry, tagged with the link so a refusal can name it.
                        var lg = (YMap)arg;
                        calls.Add(Obj([.. lg.Items.Select(kv => (kv.Key, kv.Value))]));
                        break;
                }
            }
        return calls;
    }

    // The output key that declares a review; a sample may also use the word as a state, trigger or role.
    internal const string ReviewKey = "review";
    private const string LinkGuardKey = "@link-guard";
    private static readonly string[] LinkGuardKeys = [.. ProductYamlKeywords.LinkGuard];

    private const string FacetsRemoved =
        "removed: constraints are 'holds: [{schema: <JSON Schema over the item's parts>, in?: <states>, code?, message?}]' under the type, or keywords on the part schema (scripts/convert-workflow.ps1 converts)";

    // Type `holds:`: a list of {schema, in?, code?, message?}. The schema is JSON Schema 2020-12 over the item's parts by name; each
    // property it names and each `required` name is a declared part or a system field. `in` limits it to states.
    private static List<Constraint> HoldsOf(YNode node, string path, World world, IReadOnlyList<StateSets> sets)
    {
        var result = new List<Constraint>();
        var i = 0;
        foreach (var entry in Seq(node, path))
        {
            var ep = $"{path}[{i++}]";
            var m = Map(entry, ep, "schema", "in", "code", "message");
            var schema = SchemaMap(Req(m, "schema", ep), Join(ep, "schema"));
            result.Add(HoldsConstraint(schema, Join(ep, "schema"), world, OptStr(m, "code", ep), OptStr(m, "message", ep),
                Opt(m, "in") is { } inNode ? Selector(inNode, Join(ep, "in"), sets) : null));
        }
        return result;
    }

    private static Constraint HoldsConstraint(IReadOnlyDictionary<string, object?> schema, string path, World world, string? code, string? message, IReadOnlyList<string>? states)
    {
        if (OutputSchema.Lint(schema) is { } bad) throw YamlLoadException.At("invalid-value", path, bad);
        Unanchored(schema, path, world.Warnings);
        var named = new List<string>();
        if (schema.GetValueOrDefault("properties") is IReadOnlyDictionary<string, object?> props) named.AddRange(props.Keys);
        if (schema.GetValueOrDefault("required") is IEnumerable<object?> req) named.AddRange(req.OfType<string>().Where(n => !named.Contains(n)));
        foreach (var name in named.Where(n => !SystemParts.Names.Contains(n) && !world.Parts.Declares(n)))
            throw Undeclared(path, name);
        var parts = named.Where(world.Parts.Declares).ToDictionary(n => n, n => (object?)PartInfo(world.Parts.Parts[n]), StringComparer.Ordinal);
        var arg = new Dictionary<string, object?>(StringComparer.Ordinal) { ["schema"] = schema, ["parts"] = parts };
        return Constraints.Make(named.FirstOrDefault() ?? "holds", Predicates.Holds, arg, code, message, states);
    }

    // What a holds check needs of a part: its title and aw-message for the wording, and the kind of a link part.
    private static Dictionary<string, object?> PartInfo(PartDefinition part)
    {
        var info = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (part.Title is { } title) info["title"] = title;
        if (part.Message is { } msg) info["messages"] = msg.ByKeyword.ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal);
        if (part.Link is { } link) info["link"] = link.Kind;
        return info;
    }

    // Part-level rules every type carries: `aw-key` and `aw-unique` (no two entries share the property), `aw-unique-across: type`.
    private static void ApplyPartRules(World world)
    {
        var rules = new List<Constraint>();
        foreach (var (name, part) in world.Parts.Parts)
        {
            var code = $"{name}-not-unique";
            foreach (var property in new[] { part.Key?.Property }.Concat(part.Unique?.Properties ?? []).OfType<string>().Distinct())
                rules.Add(Constraints.Make($"{name}.{property}", Predicates.Unique, true, code));
            if (part.UniqueAcross is not null) rules.Add(Constraints.Make(name, Predicates.Unique, "items", code));
        }
        foreach (var shape in world.Shapes.Values) shape.Constraints.AddRange(rules);
    }

    // `file-scope: <part>`: the part holding the type's file globs, an array of strings.
    private static string? FileScopeOf(Shape shape, string path, World world)
    {
        if (shape.FileScopeNode is not { } node) return null;
        if (node is YScalar { Plain: true, Text: "true" or "false" })
            throw YamlLoadException.At("unsupported", path, "removed: 'file-scope' names the part that holds the globs, e.g. 'file-scope: scope' with part 'scope: {type: array, items: {type: string}}' (scripts/convert-workflow.ps1 converts)");
        var name = Str(node, path);
        if (!world.Parts.Parts.TryGetValue(name, out var part)) throw Undeclared(path, name);
        if (!part.IsArray || (part.Schema.GetValueOrDefault("items") as IReadOnlyDictionary<string, object?>)?.GetValueOrDefault("type") as string != "string")
            throw YamlLoadException.At("invalid-value", path, $"the file-scope part '{name}' must be {{type: array, items: {{type: string}}}}");
        return name;
    }

    // Lint, not a refusal: JSON Schema `pattern` matches anywhere in the string unless anchored with ^ and $.
    private static void Unanchored(object? schema, string path, List<Violation> warnings)
    {
        foreach (var at in OutputSchema.UnanchoredPatterns(schema))
            warnings.Add(new Violation("pattern-unanchored", $"{path}{at[1..]}: pattern matches anywhere in the value; anchor it with ^ and $ to match the whole value."));
    }

    // Root `links:`: relation kinds. Only a kind's `if:` entries enforce anything; with none the kind is information.
    //   {name, sources, targets, cardinality?, cycles?, inverse?, if?}
    // Each `if:` entry is {command, inputs?, on?}: any command, run as a guard on the listed triggers (default [claim]) of every action
    // of the `sources` types. `claim` also stands for any action that takes a lease. A trigger no source type has is `unknown-action`.
    // `deps-satisfied` needs `link: <declared kind>`; it gets the states flagged `satisfies-dependencies` of every type as `satisfying`.
    // The guard is appended after the action's own guards. Cardinality, cycles, sources and targets are checked here but not enforced.
    private static void ApplyLinks(YNode node, World world)
    {
        var entries = Seq(node, "links");
        var kinds = new Dictionary<string, YMap>(StringComparer.Ordinal);
        var inverses = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            var ep = $"links[{i}]";
            var m = Map(entries[i], ep, LinkKeys);
            if (m.Items.ContainsKey("blocking")) throw YamlLoadException.At("unsupported", Join(ep, "blocking"), LinkIfPointer);
            var name = Str(Req(m, "name", ep), Join(ep, "name"));
            var inverse = OptStr(m, "inverse", ep);
            foreach (var (value, key) in new[] { (name, "name"), (inverse, "inverse") })
                if (value is "blocks" or "blocked-by") throw YamlLoadException.At("unsupported", Join(ep, key), LinkIfPointer);
            world.LinkNames.Add(name);
            if (inverse is not null) world.LinkNames.Add(inverse);
            world.LinkKinds.Add(new LinkKind(name, inverse));
            if (!kinds.TryAdd(name, m) || inverses.Contains(name) || (inverse is not null && (kinds.ContainsKey(inverse) || !inverses.Add(inverse) || inverse == name)))
                throw YamlLoadException.At("invalid-value", ep, $"link kind '{name}' or its inverse is declared twice");
            foreach (var key in new[] { "sources", "targets" })
                foreach (var t in Names(Req(m, key, ep), Join(ep, key)))
                    if (!world.Shapes.ContainsKey(t)) throw YamlLoadException.At("unknown-type", Join(ep, key), $"unknown type '{t}'");
            if (Opt(m, "cardinality") is { } card && Str(card, Join(ep, "cardinality")) is not ("one" or "many"))
                throw YamlLoadException.At("invalid-value", Join(ep, "cardinality"), "expected one or many");
            if (Opt(m, "cycles") is { } cycles) Bool(cycles, Join(ep, "cycles"));
            // Declared link rules become constraints on the kind's facet entry, on every type: any type may hold the link, the rule says which may.
            var facet = $"{Relations.Key}.{name}";
            var rules = new List<Constraint> { Constraints.Make(facet, Predicates.Sources, Names(m.Items["sources"], Join(ep, "sources")).Cast<object?>().ToList()), Constraints.Make(facet, Predicates.Targets, Names(m.Items["targets"], Join(ep, "targets")).Cast<object?>().ToList()) };
            if (Opt(m, "cardinality") is { } one && Str(one, Join(ep, "cardinality")) == "one") rules.Add(Constraints.Make(facet, Predicates.Max, 1L));
            if (Opt(m, "cycles") is { } noCycles && !Bool(noCycles, Join(ep, "cycles"))) rules.Add(Constraints.Make(facet, Predicates.Acyclic, true));
            foreach (var rule in rules)
            {
                if (Constraints.Declare(rule, FacetShapes.Links) is { } bad) throw YamlLoadException.At("invalid-value", ep, bad.Message);
                foreach (var shape in world.Shapes.Values) shape.Constraints.Add(rule);
            }
        }

        var satisfying = new YMap(world.Shapes.Where(kv => kv.Value.SatisfiesDependencies.Count > 0)
            .ToDictionary(kv => kv.Key, kv => (YNode)new YSeq([.. kv.Value.SatisfiesDependencies.Select(Scalar)]), StringComparer.Ordinal));
        for (var i = 0; i < entries.Count; i++)
        {
            var ep = $"links[{i}]";
            var link = (YMap)entries[i];
            var kind = Str(link.Items["name"], Join(ep, "name"));
            if (Opt(link, "if") is not { } ifNode) continue;
            var sources = Names(link.Items["sources"], Join(ep, "sources"));
            var guards = Seq(ifNode, Join(ep, "if"));
            for (var j = 0; j < guards.Count; j++)
            {
                var gp = $"{Join(ep, "if")}[{j}]";
                var g = Map(guards[j], gp, LinkGuardKeys);
                var command = Str(Req(g, "command", gp), Join(gp, "command"));
                var inputs = Opt(g, "inputs") is { } inn ? new Dictionary<string, YNode>(AsMap(inn, Join(gp, "inputs")).Items) : [];
                var on = Opt(g, "on") is { } onNode ? Names(onNode, Join(gp, "on")) : ["claim"];
                if (command == "deps-satisfied")
                {
                    if (!inputs.TryGetValue("link", out var linkNode)) throw YamlLoadException.At("missing-key", Join(gp, "inputs"), "deps-satisfied in a link needs 'link: <kind>'");
                    var named = Str(linkNode, Join(gp, "inputs.link"));
                    if (!kinds.ContainsKey(named)) throw YamlLoadException.At("unknown-link", Join(gp, "inputs.link"), $"no link kind '{named}' is declared");
                    inputs["satisfying"] = satisfying;
                }
                var tagged = Obj(("command", Scalar(command)), ("inputs", new YMap(inputs)), ("link", Scalar(kind)));
                var matched = 0;
                foreach (var type in sources)
                {
                    var resolved = world.Shapes[type].Resolved;
                    for (var k = 0; k < resolved.Count; k++)
                    {
                        var r = resolved[k];
                        if (r.State == WorkflowEvents.NewState || IsSide(r.Body)) continue;
                        if (!on.Any(t => t == r.Trigger || (t == "claim" && Takes(r.Body)))) continue;
                        var items = new Dictionary<string, YNode>(r.Body.Items)
                        {
                            ["if"] = new YSeq([.. r.Body.Items.TryGetValue("if", out var own) ? IfMaps(own, "if") : [], Obj((LinkGuardKey, tagged))]),
                        };
                        resolved[k] = (r.State, r.Trigger, r.Path, new YMap(items));
                        matched++;
                    }
                }
                if (matched == 0)
                    throw YamlLoadException.At("unknown-action", Join(gp, "on"), $"no action of {string.Join(", ", sources)} is triggered by {string.Join(", ", on)}");
            }
        }
    }

    // `children: {type: <child type | types>, all-in | any-in | none-in: <state selector>, min: N}`. The selector is a state name, a list,
    // a class word or {class: <word>}, resolved per child type from that type's flags and united. `min` is the least number of such
    // children (default 1 for all-in, so an empty set is not "all done"; 0 for any-in and none-in).
    private static YMap ChildrenGuard(YNode arg, string path, World world)
    {
        var (types, op, states, min) = ChildSpec(Map(arg, path, "type", "of", "all-in", "any-in", "none-in", "min"), path, world);
        return Call($"children-{op}", ("states", new YSeq([.. states.Select(Scalar)])), ("types", new YSeq([.. types.Select(Scalar)])),
            ("min", Scalar(min.ToString(CultureInfo.InvariantCulture))));
    }

    private static (List<string> Types, string Op, List<string> States, int Min) ChildSpec(YMap m, string path, World world)
    {
        if (m.Items.ContainsKey("of")) throw YamlLoadException.At("unsupported", Join(path, "of"), "renamed to 'type'");
        var of = Names(Req(m, "type", path), Join(path, "type"));
        foreach (var t in of)
            if (!world.Shapes.ContainsKey(t)) throw YamlLoadException.At("unknown-type", Join(path, "type"), $"unknown type '{t}'");
        var ops = new[] { "all-in", "any-in", "none-in" }.Where(m.Items.ContainsKey).ToList();
        if (ops.Count != 1) throw YamlLoadException.At("invalid-value", path, "expected exactly one of all-in, any-in, none-in");
        var states = StateSelector(m.Items[ops[0]], Join(path, ops[0]), of, world);
        var min = m.Items.TryGetValue("min", out var mn) ? Int(mn, Join(path, "min")) : ops[0] == "all-in" ? 1 : 0;
        if (min < 0) throw YamlLoadException.At("invalid-value", Join(path, "min"), "expected zero or more");
        return (of, ops[0], states, min);
    }

    // `derived:` under a type; see DerivedRules.cs for the rule and the three conditions. `children` takes the child-guard grammar flat
    // (`children: <type>` beside all-in/any-in/none-in/min); `child` is refused.
    private static IReadOnlyList<DerivedRule> ParseDerived(string typeName, Shape shape, World world)
    {
        if (shape.DerivedNode is not { } node) return [];
        var path = Join(Join("types", typeName), "derived");
        var rules = new List<DerivedRule>();
        var items = Seq(node, path);
        for (var i = 0; i < items.Count; i++)
        {
            var rp = $"{path}[{i}]";
            var r = Map(items[i], rp, "name", "state", "when");
            var name = Str(Req(r, "name", rp), Join(rp, "name"));
            string? state = null;
            if (Opt(r, "state") is { } sn)
            {
                state = Str(sn, Join(rp, "state"));
                if (!shape.Names.Contains(state)) throw YamlLoadException.At("unknown-state", Join(rp, "state"), $"unknown state '{state}'");
            }
            if (!r.Items.ContainsKey("when") && state is null) throw YamlLoadException.At("missing-key", rp, "a derived rule needs 'state' or 'when'");
            var when = new List<DerivedCondition>();
            if (Opt(r, "when") is { } wn)
            {
                var conds = wn is YMap ? [wn] : Seq(wn, Join(rp, "when"));
                for (var j = 0; j < conds.Count; j++)
                    when.Add(DerivedCond(conds[j], $"{Join(rp, "when")}[{j}]", world));
            }
            rules.Add(new DerivedRule(name, state, when));
        }
        return rules;
    }

    private static DerivedCondition DerivedCond(YNode node, string path, World world)
    {
        var m = AsMap(node, path);
        if (m.Items.ContainsKey("child")) throw YamlLoadException.At("unsupported", Join(path, "child"), "renamed to 'children'");
        var kinds = new[] { "children", "lease", "activity" }.Where(m.Items.ContainsKey).ToList();
        if (kinds.Count != 1) throw YamlLoadException.At("invalid-value", path, "expected exactly one of children, lease, activity");
        switch (kinds[0])
        {
            case "children":
                var flat = new Dictionary<string, YNode>(m.Items);
                flat["type"] = flat["children"];
                flat.Remove("children");
                var (types, op, states, min) = ChildSpec(Map(new YMap(flat), path, "type", "all-in", "any-in", "none-in", "min"), path, world);
                return new DerivedChildren(types, op, states, min);
            case "lease":
                Map(node, path, "lease");
                var held = Str(m.Items["lease"], Join(path, "lease"));
                if (held is not ("held" or "free")) throw YamlLoadException.At("invalid-value", Join(path, "lease"), "expected held or free");
                return new DerivedLease(held == "held");
            default:
                var a = Map(node, path, "activity", "outcome", "unresolved");
                return new DerivedActivity(Str(a.Items["activity"], Join(path, "activity")), OptStr(a, "outcome", path),
                    Opt(a, "unresolved") is { } un && Bool(un, Join(path, "unresolved")));
        }
    }

    // `iterations: {of: <state>, fewer-than: N | at-least: N, reset-on: [<state>...]}`: how often the item has entered `of`.
    // fewer-than lowers to log-entered (true while entries < N), at-least to log-reached (true once entries >= N). Entries before the
    // last entry into a reset-on state do not count; self loops and returns do not count (see LogCommands).
    private static YNode Iterations(YNode arg, string path)
    {
        var m = Map(arg, path, "of", "fewer-than", "at-least", "reset-on");
        var of = Str(Req(m, "of", path), Join(path, "of"));
        var ops = new[] { "fewer-than", "at-least" }.Where(m.Items.ContainsKey).ToList();
        if (ops.Count != 1) throw YamlLoadException.At("invalid-value", path, "expected exactly one of fewer-than, at-least");
        var n = Int(m.Items[ops[0]], Join(path, ops[0]));
        if (n < 0) throw YamlLoadException.At("invalid-value", Join(path, ops[0]), "expected zero or more");
        var inputs = new List<(string Key, YNode Value)>
        {
            ("state", Scalar(of)),
            (ops[0] == "fewer-than" ? "max" : "min", m.Items[ops[0]]),
        };
        if (m.Items.TryGetValue("reset-on", out var reset)) inputs.Add(("reset-on", Scalars(reset, Join(path, "reset-on"))));
        return Call(ops[0] == "fewer-than" ? "log-entered" : "log-reached", [.. inputs]);
    }

    // A single name or a list of names, as the product allows.
    private static List<string> Names(YNode node, string path) =>
        node is YScalar ? [Str(node, path)] : StrList(node, path);

    private static YSeq Scalars(YNode node, string path) => new(Names(node, path).Select(n => (YNode)Scalar(n)).ToList());

    private static readonly System.Text.RegularExpressions.Regex BagKey = new("^[a-z][a-z0-9-]*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly string[] ReservedBagKeys = ["output", "actor", "trigger", "caused-by"];

    private static YMap Call(string command, params (string Key, YNode Value)[] inputs) =>
        inputs.Length == 0
            ? Obj(("command", Scalar(command)))
            : Obj(("command", Scalar(command)), ("inputs", Obj(inputs)));

    private static YNode RenameEvents(YNode node, string path) => node switch
    {
        YScalar { Text.Length: > 0 } s => Scalar(RenameValue(HistoryContext.Event, s.Text, path)),
        YSeq q => new YSeq([.. q.Items.Select((n, i) => n is YScalar { Text.Length: > 0 } e ? Scalar(RenameValue(HistoryContext.Event, e.Text, $"{path}[{i}]")) : n)]),
        _ => node,
    };

    private static YNode RenameSteps(YNode node, string path) => node is not YSeq q ? node : new YSeq([.. q.Items.Select((entry, i) => entry switch
    {
        YScalar { Text.Length: > 0 } c => Scalar(RenameValue(HistoryContext.CommandName, c.Text, $"{path}[{i}]")),
        YMap { } m when m.Items.GetValueOrDefault("command") is YScalar { Text.Length: > 0 } c => new YMap(new Dictionary<string, YNode>(m.Items, StringComparer.Ordinal)
        {
            ["command"] = Scalar(RenameValue(HistoryContext.CommandName, c.Text, Join($"{path}[{i}]", "command"))),
        }),
        _ => entry,
    })]);

    private static YNode RenameGuards(YNode node, string path) => node switch
    {
        YSeq q => new YSeq([.. q.Items.Select((n, i) => RenameKeys(HistoryContext.Guard, n, $"{path}[{i}]"))]),
        _ => RenameKeys(HistoryContext.Guard, node, path),
    };

    // The entry overlays the template named by `uses` (or by its own trigger when one exists); anything beyond roles/to fails.
    // A template may itself say `uses: <template>`: the chain is merged base first, each layer over the one it uses. A cycle is `invalid-value`.
    private static YMap Resolve(string trigger, YNode node, string path, IReadOnlyDictionary<string, YNode> templates)
    {
        node = RenameKeys(HistoryContext.Action, node, path);
        var own = node is YScalar { Text: "" } ? new YMap(new Dictionary<string, YNode>()) : Map(node, path, [.. ActionKeys, .. ExtraKeys(node)]);
        var explicitUses = Opt(own, "uses") is { } u ? Str(u, Join(path, "uses")) : null;
        var uses = explicitUses ?? trigger;
        var merged = new Dictionary<string, YNode>(StringComparer.Ordinal);
        if (templates.ContainsKey(uses)) merged = TemplateChain(uses, templates, Join(path, "uses"), []);
        else if (explicitUses is not null)
            throw YamlLoadException.At("unknown-template", Join(path, "uses"), $"unknown action template '{uses}'");
        Overlay(merged, own, path);
        if (merged.TryGetValue("on", out var onNode)) merged["on"] = RenameEvents(onNode, Join(path, "on"));
        // The lease checks read `do:` and `if:` of the resolved body, so their renames apply here, once, as well as at the lowering sites.
        if (merged.TryGetValue("do", out var doNode)) merged["do"] = RenameSteps(doNode, Join(path, "do"));
        if (merged.TryGetValue("if", out var ifNode)) merged["if"] = RenameGuards(ifNode, Join(path, "if"));
        foreach (var key in merged.Keys.Where(k => !ActionKeys.Contains(k)))
            throw YamlLoadException.At("unsupported", Join(path, key), History.Message(HistoryContext.Action, key) ?? "action key not lowered yet");
        return new YMap(merged);
    }

    // The template's keys with the templates it uses merged under them. `seen` holds the chain so far (cycle check).
    private static Dictionary<string, YNode> TemplateChain(string name, IReadOnlyDictionary<string, YNode> templates, string usesPath, List<string> seen)
    {
        if (seen.Contains(name))
            throw YamlLoadException.At("invalid-value", usesPath, $"action templates use each other in a cycle: {string.Join(" -> ", seen.Append(name))}");
        seen.Add(name);
        var tp = Join("actions", name);
        var template = Map(templates[name], tp, [.. ActionKeys, .. ExtraKeys(templates[name])]);
        var merged = new Dictionary<string, YNode>(StringComparer.Ordinal);
        if (Opt(template, "uses") is { } next)
        {
            var baseName = Str(next, Join(tp, "uses"));
            if (!templates.ContainsKey(baseName)) throw YamlLoadException.At("unknown-template", Join(tp, "uses"), $"unknown action template '{baseName}'");
            merged = TemplateChain(baseName, templates, Join(tp, "uses"), seen);
        }
        Overlay(merged, template, tp);
        return merged;
    }

    // `if`, `do` and `effects` compose with the layer below: guards AND, steps and effects append (lower layer first). Other keys replace.
    private static void Overlay(Dictionary<string, YNode> merged, YMap layer, string path)
    {
        foreach (var (k, v) in layer.Items.Where(p => p.Key != "uses"))
        {
            if (k == "if" && merged.TryGetValue(k, out var tIf)) merged[k] = new YSeq([.. IfMaps(tIf, Join(path, k)), .. IfMaps(v, Join(path, k))]);
            else if (k == "do" && merged.TryGetValue(k, out var tDo)) merged[k] = new YSeq([.. Seq(tDo, Join(path, k)), .. Seq(v, Join(path, k))]);
            else if (k == "effects" && merged.TryGetValue(k, out var tFx)) merged[k] = new YSeq([.. Seq(tFx, Join(path, k)), .. Seq(v, Join(path, k))]);
            else merged[k] = v;
        }
    }

    // `if:` is one mapping of guards or a list of such mappings (lists are what composition and `shared` produce).
    private static List<YNode> IfMaps(YNode node, string path) =>
        node is YSeq q ? [.. q.Items.Select((n, i) => (YNode)Map(n, $"{path}[{i}]", [.. ExtraKeys(n)]))] : [AsMap(node, path)];

    // A mapping with free keys (Resolve reports action keys it cannot lower as `unsupported`, not `unknown-key`).
    private static YMap AsMap(YNode node, string path) => Map(node, path, [.. ExtraKeys(node)]);

    private static IEnumerable<string> ExtraKeys(YNode node) => node is YMap m ? m.Items.Keys : [];

    private static YScalar Scalar(string text) => new(text, true);

    private static YMap Obj(params (string Key, YNode Value)[] items) =>
        new(items.ToDictionary(i => i.Key, i => i.Value, StringComparer.Ordinal));
}
