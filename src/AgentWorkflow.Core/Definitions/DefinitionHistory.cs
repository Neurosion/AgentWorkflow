using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

/// <summary>Where in a workflow definition a removed name is looked up.</summary>
public enum HistoryContext
{
    /// <summary>Top-level keys of the document.</summary>
    Root,
    /// <summary>Keys of a type body when it declares how a root item is created.</summary>
    Create,
    /// <summary>Keys of a state mapping.</summary>
    State,
    /// <summary>Guard names under an <c>if:</c>.</summary>
    Guard,
    /// <summary>Keys of an action.</summary>
    Action,
    /// <summary>Keys of a move's output block.</summary>
    Output,
    /// <summary>Event names under <c>on:</c>.</summary>
    Event,
    /// <summary>Command names in a <c>do:</c>, <c>before:</c> or <c>after:</c> step.</summary>
    CommandName,
}

/// <summary>One name of an earlier format that the loader refuses, with the pointer to what replaced it.</summary>
public abstract record HistoryEntry(HistoryContext Context, string Message)
{
    /// <summary>True when <paramref name="name"/> is the refused name.</summary>
    public abstract bool Matches(string name);

    /// <summary>An exact name.</summary>
    public sealed record Removed(HistoryContext Context, string Name, string Message) : HistoryEntry(Context, Message)
    {
        public override bool Matches(string name) => name == Name;
    }

    /// <summary>Every name starting with a prefix, except one.</summary>
    public sealed record RemovedPrefix(HistoryContext Context, string Prefix, string Except, string Message) : HistoryEntry(Context, Message)
    {
        public override bool Matches(string name) => name != Except && name.StartsWith(Prefix, StringComparison.Ordinal);
    }

    /// <summary>A key renamed in a known version: read while the running minor is the renaming minor, refused after.</summary>
    public sealed record RenamedKey(HistoryContext Context, Rename Rename) : HistoryEntry(Context, $"renamed to '{Rename.New}' in {Rename.RenamedIn}")
    {
        public override bool Matches(string name) => name == Rename.Old;
    }

    /// <summary>A value (an enumerated word or a command name) renamed in a known version, with the same window as a key.</summary>
    public sealed record RenamedValue(HistoryContext Context, Rename Rename) : HistoryEntry(Context, $"renamed to '{Rename.New}' in {Rename.RenamedIn}")
    {
        public override bool Matches(string name) => name == Rename.Old;
    }
}

/// <summary>The names of earlier workflow formats, by context. The loader refuses them with the stored message.</summary>
public sealed class DefinitionHistory(IReadOnlyList<HistoryEntry> entries)
{
    private const string RollupsRemoved =
        "removed: an advance is an action with 'on: child-settled' and 'if: {children: {of, all-in|any-in|none-in, min}}'; a gate is that 'if:' on the actions that move into the state";

    private const string IterationsRemoved =
        "removed: use 'iterations: {of: <state>, fewer-than: N | at-least: N, reset-on: [<state>...]}' under if:";

    private const string ReviewRemoved =
        "removed: 'review: {covers?: <array part with aw-key>, of?: item | parent, findings: activity-records | {child-items: <type>}}' (scripts/convert-workflow.ps1 converts)";

    private const string CreateWord = "removed: a root item is created by 'create:' under its type (roles, output) and 'root: {id-prefix, id-width}'";

    /// <summary>The names the shipped loader refuses.</summary>
    public static DefinitionHistory Shipped { get; } = new(BuildShipped());

    /// <summary>The exact names refused in <paramref name="context"/>.</summary>
    public IEnumerable<string> Names(HistoryContext context) =>
        entries.OfType<HistoryEntry.Removed>().Where(e => e.Context == context).Select(e => e.Name);

    /// <summary>The refusal message for <paramref name="name"/> in <paramref name="context"/>, or null when the name is not refused.</summary>
    public string? Message(HistoryContext context, string name) =>
        entries.FirstOrDefault(e => e is not (HistoryEntry.RenamedKey or HistoryEntry.RenamedValue) && e.Context == context && e.Matches(name))?.Message;

    /// <summary>The first of <paramref name="keys"/> (in order) refused in <paramref name="context"/>, with its message; null when none is.</summary>
    public (string Key, string Message)? FirstRemoved(HistoryContext context, IEnumerable<string> keys)
    {
        foreach (var key in keys)
            if (Message(context, key) is { } message) return (key, message);
        return null;
    }

    /// <summary>
    /// <paramref name="map"/> with every key renamed in <paramref name="context"/> replaced by its new name, in the same position. A rename inside its
    /// window adds one deprecation per path; past the window it is refused as <c>retired-name</c>; a map holding both names is <c>duplicate-name</c>.
    /// Returns <paramref name="map"/> itself when nothing is renamed.
    /// </summary>
    internal YMap RenameKeys(HistoryContext context, YMap map, string path, PackageVersion running, List<Violation> deprecations)
    {
        var renames = entries.OfType<HistoryEntry.RenamedKey>().Where(e => e.Context == context && map.Items.ContainsKey(e.Rename.Old)).ToList();
        if (renames.Count == 0) return map;
        var items = new Dictionary<string, YNode>(StringComparer.Ordinal);
        foreach (var (key, node) in map.Items)
        {
            var entry = renames.FirstOrDefault(e => e.Rename.Old == key);
            if (entry is null) { items[key] = node; continue; }
            var rename = entry.Rename;
            Refuse(rename, Join(path, key), running);
            if (map.Items.ContainsKey(rename.New))
                throw YamlLoadException.At("duplicate-name", Join(path, rename.New), $"'{rename.New}' is set here and as '{rename.Old}' at {Join(path, rename.Old)}; keep only '{rename.New}'");
            items[rename.New] = node;
            Deprecate(rename, Join(path, key), running, deprecations);
        }
        return new YMap(items);
    }

    /// <summary><paramref name="value"/> with a rename in <paramref name="context"/> applied; same window rules as <see cref="RenameKeys"/>.</summary>
    internal string RenameValue(HistoryContext context, string value, string path, PackageVersion running, List<Violation> deprecations)
    {
        var entry = entries.OfType<HistoryEntry.RenamedValue>().FirstOrDefault(e => e.Context == context && e.Rename.Old == value);
        if (entry is null) return value;
        Refuse(entry.Rename, path, running);
        Deprecate(entry.Rename, path, running, deprecations);
        return entry.Rename.New;
    }

    private static string Join(string path, string key) => path.Length == 0 ? key : $"{path}.{key}";

    private static void Refuse(Rename rename, string path, PackageVersion running)
    {
        if (RenameWindow.Of(rename, running) == RenameStatus.Honoured) return;
        throw YamlLoadException.At("retired-name", path, $"'{rename.Old}' was renamed to '{rename.New}' in {rename.RenamedIn} and is no longer read. Running {running}. Use '{rename.New}'.");
    }

    private static void Deprecate(Rename rename, string path, PackageVersion running, List<Violation> deprecations)
    {
        if (deprecations.Any(d => d.Code == "renamed" && d.Target == path)) return;
        deprecations.Add(new Violation("renamed",
            $"{path}: '{rename.Old}' was renamed to '{rename.New}' in {rename.RenamedIn}; still read in {rename.RenamedIn.Major}.{rename.RenamedIn.Minor}.x, refused from the next minor. Running {running}.", path));
    }

    private static List<HistoryEntry> BuildShipped()
    {
        var entries = new List<HistoryEntry>();
        void Add(HistoryContext context, string name, string message) => entries.Add(new HistoryEntry.Removed(context, name, message));

        // Keys of earlier formats on states, actions and guards: refused with a pointer to what replaced them (no aliases).
        (string Name, string Message)[] stepKeys =
        [
            ("guards", "renamed to 'if'"),
            ("kind", "removed: a state with no outgoing transition of its own is terminal"),
            ("keep-lease", "removed: a move never touches the lease; put 'lease-release' in do: where the lease should end"),
            ("keep-assignee", "removed: a move never touches the assignee; put 'unassign' in do: where the pin should clear"),
            ("resume-to", "renamed to 'return-to'"),
            ("enter-if", "removed: a gate is 'if:' on the actions that move into the state"),
            ("gates", RollupsRemoved),
            ("advances", RollupsRemoved),
            ("max-entries", IterationsRemoved),
            ("min-entries", IterationsRemoved),
        ];
        foreach (var context in new[] { HistoryContext.State, HistoryContext.Guard, HistoryContext.Action })
            foreach (var (name, message) in stepKeys) Add(context, name, message);

        Add(HistoryContext.Root, "rollups", RollupsRemoved);
        Add(HistoryContext.Root, "gates", RollupsRemoved);
        Add(HistoryContext.Root, "advances", RollupsRemoved);
        Add(HistoryContext.Root, "finding-type", "removed: finding items come from 'output.review.findings' or 'output.children' on the action that files them");
        Add(HistoryContext.Root, "children", "removed: allowed child types come from 'output.children', 'parent-in' and 'output.review', not a table");
        Add(HistoryContext.Root, "fields", "removed: declare each field under 'parts:' as a JSON Schema, e.g. 'estimate: {type: number}' (scripts/convert-workflow.ps1 converts)");
        Add(HistoryContext.Root, "criteria", "removed: acceptance criteria are a part: declare 'criteria' under 'parts:' (scripts/convert-workflow.ps1 converts)");

        // Output keys of earlier formats: parts are written by binding move schema properties to them.
        Add(HistoryContext.Output, "title", "removed: declare a 'title' part (and 'label: title') and add 'title' to the move schema; a property named after a part writes it (scripts/convert-workflow.ps1 converts)");
        Add(HistoryContext.Output, "sections", "removed: declare each section as a string part with a contentMediaType and add it to the move schema; a property named after a part writes it");
        Add(HistoryContext.Output, "edit", "removed: a move schema property named after a part writes it with mode replace; for another mode use 'bind: {<property>: {part: <part>, mode: <mode>}}' (scripts/convert-workflow.ps1 converts)");
        Add(HistoryContext.Output, "items", "renamed: 'children: {items: {types: [<type>...]}}' files output.items as children; the property name is the key (scripts/convert-workflow.ps1 converts)");
        Add(HistoryContext.Output, "feedback", ReviewRemoved);
        Add(HistoryContext.Output, "criteria-of", ReviewRemoved);
        Add(HistoryContext.Output, "relations", "removed: declare a link part {type: array, items: {type: string}, aw-link: <kind>} and add it to the move schema as a list of ids (scripts/convert-workflow.ps1 converts)");

        // Type keys of earlier formats for creating a root item.
        Add(HistoryContext.Create, "start", CreateWord);
        entries.Add(new HistoryEntry.RemovedPrefix(HistoryContext.Create, "file-", "file-scope", CreateWord));
        return entries;
    }
}
