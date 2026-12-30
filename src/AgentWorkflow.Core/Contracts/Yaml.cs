namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT.

public static class Cascade
{
    public const int DefaultMaxSteps = 50;
}

// Everything needed to build an Engine from one YAML document. Registry = built-ins + the document's process commands.
// Actions = explicit actions followed by lowered state-machine moves (explicit first, so they win in definition order).
// CascadeMaxSteps: root `cascade: {max-steps}` (default 50, as the product). The host passes it as EngineOptions.MaxSteps; the engine counts
// events in one fire (the first one, effects, rollups), which is at least the number of state changes the product counts.
public sealed record LoadedDefinition(
    StateMachine Machine,
    IReadOnlyList<ActionDefinition> Actions,
    IReadOnlyList<ProcessCommandDefinition> Commands,
    ICommandRegistry Registry,
    IReadOnlyCollection<string>? Terminal = null,
    RootIdRule? RootId = null,
    IReadOnlyList<DerivedRule>? Derived = null,
    int CascadeMaxSteps = Cascade.DefaultMaxSteps,
    IReadOnlyList<Constraint>? Constraints = null,
    DefinitionReads? Reads = null,
    PartSet? Parts = null,
    IReadOnlyList<Violation>? Warnings = null)
{
    // Renamed names this document still uses inside their window, one per YAML path.
    public IReadOnlyList<Violation> Deprecations { get; init; } = [];

    // The root `id:` (the workflow's display name); null when the file has none.
    public string? Id { get; init; }

    // Text for people from `description:`; the engine never reads it. Keyed by DescriptionKey.
    public IReadOnlyDictionary<DescriptionKey, string> Descriptions { get; init; } = new Dictionary<DescriptionKey, string>();

    // `display:` of the loaded type; null when the author wrote none.
    public string? TypeDisplayName { get; init; }
}

// What the read tools need from a document beyond the actions. Stages: type -> state -> its `context:` projection (every state of the
// type has an entry, empty when none is declared). Links: the declared kinds and their inverse names. Fields: declared part names.
// FileScopeParts: type -> the part holding its items' file globs (type `file-scope: <part>`). Displays: how each part reads as text.
// Label: the root `label:` part, the item's display name.
public sealed record DefinitionReads(
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, StageContext>> Stages, IReadOnlyList<LinkKind> Links, IReadOnlyList<string> Fields,
    RoleAccess? Access = null, IReadOnlyDictionary<string, string>? FileScopeParts = null, IReadOnlyList<PartDisplay>? Displays = null,
    string? Label = null)
{
    // The item's text for a part, by part name: a section as written, a list one line per entry, anything else as compact JSON.
    // Null when the part is undeclared or the item holds no non-blank value.
    public string? Text(ItemSnapshot item, string part) =>
        (Displays ?? []).FirstOrDefault(d => d.Part.Name == part) is { } d && d.Text(item.Fields.GetValueOrDefault(part)) is { } text && text.Trim().Length > 0 ? text : null;

    // The label part's value; null when the definition has no label or the item none.
    public string? LabelOf(ItemSnapshot item) => Label is not null ? item.Fields.GetValueOrDefault(Label) as string : null;

    // Every section and list part the item holds, keyed by part name, in declaration order.
    public IReadOnlyList<KeyValuePair<string, string>> Sections(ItemSnapshot item) =>
        [.. (Displays ?? []).Where(d => d.Form != PartForm.Inline)
            .Select(d => new KeyValuePair<string, string?>(d.Part.Name, d.Text(item.Fields.GetValueOrDefault(d.Part.Name))))
            .Where(p => p.Value is { } t && t.Trim().Length > 0).Select(p => new KeyValuePair<string, string>(p.Key, p.Value!))];

    // Every inline part the item holds, part name -> stored value, in declaration order.
    public IReadOnlyDictionary<string, object?> Inline(ItemSnapshot item) =>
        (Displays ?? []).Where(d => d.Form == PartForm.Inline && item.Fields.GetValueOrDefault(d.Part.Name) is not null)
            .ToDictionary(d => d.Part.Name, d => item.Fields[d.Part.Name], StringComparer.Ordinal);

    public IEnumerable<string> Types => Stages.Keys;

    public IReadOnlyList<string> FileScopeTypes => [.. FileScopeParts?.Keys ?? []];

    public string? FileScopePart(string? type) => type is not null ? FileScopeParts?.GetValueOrDefault(type) : null;
}

// A state's `context:`: the item parts a holder reads there and the parent parts it may fetch, by part name. ByRole:
// `as: {<role>: {context}}` replaces the state's own for that role.
public sealed record StageContext(
    IReadOnlyList<string> Parts, IReadOnlyList<string> Parent, IReadOnlyDictionary<string, StageContext>? ByRole = null)
{
    public StageContext For(string role) => ByRole?.GetValueOrDefault(role) ?? this;
}

public sealed record LinkKind(string Name, string? Inverse);

// Who may do what outside the actions. Declared: the `roles:` list. DefinitionReaders and Operators: the `definition-readers:` and
// `operators:` lists with role sets expanded; null = omitted, which means every role that holds no claim; empty = nobody.
public sealed record RoleAccess(IReadOnlyList<string> Declared, IReadOnlyList<string>? DefinitionReaders, IReadOnlyList<string>? Operators);

// Root item ids of a type that has `create:`: "<Prefix><n>", n zero-padded to Width.
public sealed record RootIdRule(string Prefix, int Width);

// Where a `description:` was written. Type text: State and Action null. State text: Action null. Move text: State = the action's From,
// Action = ActionDefinition.Name as held by the containing definition (LoadedDefinition: per-type name; CombinedDefinition: "{type}:{name}").
public sealed record DescriptionKey(string Type, string? State = null, string? Action = null);

// Several types in one engine: actions are typed (ActionDefinition.Type); Initials maps type -> initial state.
// Terminal maps type -> its terminal states (those with no outgoing transition of their own).
public sealed record CombinedDefinition(
    IReadOnlyList<ActionDefinition> Actions,
    IReadOnlyDictionary<string, string> Initials,
    ICommandRegistry Registry,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Terminal = null,
    IReadOnlyDictionary<string, RootIdRule>? RootIds = null,
    IReadOnlyDictionary<string, IReadOnlyList<DerivedRule>>? Derived = null,
    int CascadeMaxSteps = Cascade.DefaultMaxSteps,
    ConstraintSet? Constraints = null,
    DefinitionReads? Reads = null,
    PartSet? Parts = null,
    IReadOnlyList<Violation>? Warnings = null)
{
    // Renamed names this document still uses inside their window, one per YAML path.
    public IReadOnlyList<Violation> Deprecations { get; init; } = [];

    // The root `id:` (the workflow's display name); null when the file has none.
    public string? Id { get; init; }

    // Text for people from `description:`; the engine never reads it. Keyed by DescriptionKey.
    public IReadOnlyDictionary<DescriptionKey, string> Descriptions { get; init; } = new Dictionary<DescriptionKey, string>();

    // Name people read for a type, from `display:`; a type without one has no entry. The engine never reads it.
    public IReadOnlyDictionary<string, string> TypeDisplayNames { get; init; } = new Dictionary<string, string>();

    public EngineOptions ToEngineOptions(IClock? logClock = null) => new(MaxSteps: CascadeMaxSteps, LogClock: logClock, Constraints: Constraints, Parts: Parts);
}

// All-or-nothing: the first problem is returned as a Violation whose Message starts with the YAML path ("moves[2].to: ...").
// Codes: yaml-syntax, unknown-key, missing-key, invalid-value, duplicate-name, unknown-state, unknown-command,
//        unknown-template, unknown-role-set, terminal-exit, plus any code ActionChecker returns (if-not-reads, if-side-effects, writes-outside-do).
public interface IDefinitionLoader
{
    Outcome<LoadedDefinition> Load(string yaml);
}

// YAML shape (kebab-case keys; unknown keys are an error):
//
//   initial: backlog
//   states: [backlog, in-analysis, done]
//   terminal: [done]                       # optional; no move may leave a terminal state
//   role-sets: { devs: [dev, lead] }       # optional; `@devs` in roles: expands the set (unknown `@x` = unknown-role-set; plain names are roles);
//                                          #   built-in sets: `everyone` = every role mentioned anywhere in the document plus "system"
//   commands:                              # process commands (ProcessCommandDefinition); built-ins are always available
//     analyze:
//       effect: reads | writes             # required
//       exec: dotnet                       # required
//       args: ["{path}"]                   # optional
//       inputs: { path: "[a-z/]+" }        # optional; regex, full-match
//       ok-exit: [0, 1]                    # optional, default [0]
//       json: true                         # optional, default false
//       timeout: 30s                       # optional; s | m | ms suffix
//       env: [PATH]                        # optional
//       max-output: 65536                  # optional
//       cwd: some/dir                      # optional
//   moves:                                 # StateMove; `from: non-terminal` expands to every non-terminal state
//     - { trigger: submit, from: backlog, to: in-analysis, roles: [dev] }
//   templates:                             # optional partial actions
//     audited: { do: [ { command: emit, inputs: { event: audited } } ] }
//   actions:                               # ActionDefinition
//     - name: analyze-on-enter
//       uses: audited                      # optional; template keys fill in what the action omits (action keys win; lists are replaced, not merged)
//       from: in-analysis                  # required
//       on: { event: entered, data: { state: in-analysis } }   # required
//       roles: [system]                    # required, non-empty
//       if:     { command: compare, inputs: { left: 1, op: "==", right: 1 } }   # optional CommandCall
//       before: [ { command: analyze, inputs: { path: src }, as: analysis } ]   # CommandCall: command, inputs, as, if
//       do:     [ ... ]
//       after:  [ ... ]
