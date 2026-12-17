using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// Who may call which tool, read from the loaded definition: a role sees a tool only when the definition gives it a use for it.
// A session role is any role the definition declares or some action or create names (the system role never is).
public sealed class EngineAccess(IReadOnlyList<ActionDefinition> actions, DefinitionReads reads, IReadOnlyList<CreateOffer> creates)
{
    private const string System = "system";
    private const string Answer = "answer";

    public IReadOnlySet<string> Roles { get; } = actions.SelectMany(a => a.Roles).Concat(reads.Access?.Declared ?? []).Where(r => r != System).ToHashSet(StringComparer.Ordinal);

    public static bool Claims(ActionDefinition a) => a.Do?.Any(c => c.Name == "lease-take") == true;

    public static string Trigger(ActionDefinition a) => a.On.Data?.GetValueOrDefault("trigger") as string ?? a.On.Name;

    // Types the role holds a claim on.
    public IReadOnlySet<string> Owned(string role) =>
        actions.Where(a => a.Roles.Contains(role) && Claims(a)).SelectMany(a => a.Type is null ? reads.Types : [a.Type]).ToHashSet(StringComparer.Ordinal);

    // Roles that may be pinned to an item of the type: those holding a claim on it.
    public IReadOnlyList<string> Assignable(string type) =>
        [.. actions.Where(a => Claims(a) && (a.Type is null || a.Type == type)).SelectMany(a => a.Roles).Where(r => r != System).Distinct()];

    // Roles that hold a claim: the ones a run launches an agent for.
    public IReadOnlySet<string> AgentRoles => Roles.Where(r => Owned(r).Count > 0).ToHashSet(StringComparer.Ordinal);

    // Item types the submit move files as children (its `output.items`).
    public IReadOnlyList<string> Filed(string type, string state, string trigger) =>
    [
        .. actions
            .Where(a => (a.Type is null || a.Type == type) && a.From == state && a.On.Name == "submit" && Trigger(a) == trigger)
            .SelectMany(a => a.Do ?? [])
            .Where(c => c.Name == "file-children")
            .SelectMany(c => c.Inputs?.GetValueOrDefault("types") as IEnumerable<object?> ?? [])
            .OfType<string>()
            .Distinct(),
    ];

    // Omitted `definition-readers:` = every role without a claim; a list names them; an empty list is nobody.
    public bool ReadsDefinition(string role) =>
        reads.Access?.DefinitionReaders is { } named ? named.Contains(role) : Owned(role).Count == 0;

    public bool IsOperator(string role) =>
        reads.Access?.Operators is { } named ? named.Contains(role) : Owned(role).Count == 0;

    public IReadOnlySet<string> For(string role)
    {
        if (!Roles.Contains(role)) return new HashSet<string>();
        var owned = Owned(role);
        var moves = actions.Where(a => a.Roles.Contains(role) && !Claims(a) && a.From != WorkflowEvents.NewState).ToList();
        var files = creates.Any(c => c.Roles.Contains(role));
        var tools = new HashSet<string>(ToolNames.ItemTools, StringComparer.Ordinal);
        Add(tools, ReadsDefinition(role) || files, [.. ToolNames.DefinitionTools]);
        Add(tools, IsOperator(role), [.. ToolNames.Operator]);
        Add(tools, moves.Any(a => Trigger(a) == Answer), ToolNames.Assign);
        Add(tools, owned.Count > 0, ToolNames.ClaimNext);
        Add(tools, moves.Count > 0, ToolNames.Submit);
        Add(tools, owned.Any(t => reads.FileScopeTypes?.Contains(t) == true), ToolNames.CheckFileScope);
        Add(tools, files, [.. ToolNames.CreateItemTools]);
        return tools;
    }

    private static void Add(HashSet<string> tools, bool when, params string[] names)
    {
        if (when) tools.UnionWith(names);
    }
}
