using System.Collections;
using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Parent/child and dependency commands over IItemIndex; see Contracts/Dispatch.cs.
public sealed class HierarchyCommands : ICommandSource
{
    private const int MaxDepth = 32;

    public IEnumerable<CommandSpec> Specs() =>
    [
        // Optional inputs: `types` keeps only children of those item types; `min` needs at least that many such children (any state).
        // Without `min`, all-in needs one child (an empty set does not pass); with `min: 0` an empty set passes.
        Reader("children-all-in", (c, ct) => Children(c, ct, 1, (kids, states) => kids.All(k => states.Contains(k.State)), WhyAll)),
        Reader("children-any-in", (c, ct) => Children(c, ct, 0, (kids, states) => kids.Any(k => states.Contains(k.State)), WhyAny)),
        Reader("children-none-in", (c, ct) => Children(c, ct, 0, (kids, states) => !kids.Any(k => states.Contains(k.State)), WhyNone)),
        Reader("parent-in", ParentIn),
        Reader("deps-satisfied", DepsSatisfied),
        Writer("emit-to", EmitToItem),
        Writer("emit-to-parent", EmitToParent),
    ];

    private static async Task<Outcome<CommandResult>> Children(
        CommandContext c, CancellationToken ct, int defaultMin, Func<IReadOnlyList<ItemSnapshot>, HashSet<string>, bool> test,
        Func<IReadOnlyList<ItemSnapshot>, HashSet<string>, int, string> why)
    {
        var states = States(c);
        if (states is null) return Missing<CommandResult>("states");
        if (c.Items is null) return NoIndex();
        var min = defaultMin;
        if (c.Inputs.TryGetValue("min", out var rawMin) && rawMin is not null
            && !int.TryParse(Str(rawMin), NumberStyles.None, CultureInfo.InvariantCulture, out min))
            return Outcome<CommandResult>.Fail("invalid-input", $"Input 'min' must be a whole number, got '{Str(rawMin)}'.");
        var kids = await c.Items.Find(new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Parent] = c.Item.Id }), ct);
        if (c.Inputs.TryGetValue("types", out var rawTypes) && rawTypes is not null)
        {
            var types = new HashSet<string>(Ids(rawTypes), StringComparer.Ordinal);
            kids = [.. kids.Where(k => Text(k.Fields, HierarchyFields.Type) is { } t && types.Contains(t))];
        }
        if (!Predicates.AtLeast(kids.Count, min)) return Done(false, $"{kids.Count} children, at least {min} needed");
        return test(kids, states) ? Done(true) : Done(false, why(kids, states, min));
    }

    private static string StateList(HashSet<string> states) => string.Join(", ", states.Order(StringComparer.Ordinal));

    private static string WhyAll(IReadOnlyList<ItemSnapshot> kids, HashSet<string> states, int min)
    {
        var waiting = kids.Where(k => !states.Contains(k.State)).Select(k => $"{k.Id} ({k.State})").ToList();
        return $"{kids.Count - waiting.Count} of {kids.Count} children are in [{StateList(states)}]; waiting on {string.Join(", ", waiting)}";
    }

    private static string WhyAny(IReadOnlyList<ItemSnapshot> kids, HashSet<string> states, int min) =>
        $"none of {kids.Count} children is in [{StateList(states)}]";

    private static string WhyNone(IReadOnlyList<ItemSnapshot> kids, HashSet<string> states, int min) =>
        $"children in [{StateList(states)}]: {string.Join(", ", kids.Where(k => states.Contains(k.State)).Select(k => $"{k.Id} ({k.State})"))}";

    private static async Task<Outcome<CommandResult>> ParentIn(CommandContext c, CancellationToken ct)
    {
        var states = States(c);
        if (states is null) return Missing<CommandResult>("states");
        if (c.Items is null) return NoIndex();
        var parentId = Text(c.Item.Fields, HierarchyFields.Parent);
        if (parentId is null) return Done(false, "the item has no parent");
        var fetched = await ItemLookup.Fetch(c.Items, parentId, ct);
        if (!fetched.IsOk) return Outcome<CommandResult>.Fail(fetched.Violation!);
        var parent = fetched.Value;
        return parent is null
            ? Outcome<CommandResult>.Fail("unknown-parent", $"Parent '{parentId}' of '{c.Item.Id}' does not exist.")
            : states.Contains(parent.State) ? Done(true) : Done(false, $"parent {parent.Id} is in {parent.State}, expected one of [{StateList(states)}]");
    }

    // Two modes. `states` (+ `ancestors`): every id in the `blocked-by` field is in one of `states`. `link` (+ `satisfying`, `ancestors`):
    // every target of that link kind (Relations facet) is in a state its type marks `satisfies-dependencies`; `satisfying` maps type ->
    // states. A target that is not satisfied fails with `link-unsatisfied` naming the target and its state; the engine turns that into
    // a refusal of the guarded action.
    private static async Task<Outcome<CommandResult>> DepsSatisfied(CommandContext c, CancellationToken ct)
    {
        if (Str(c.Inputs.GetValueOrDefault("link")) is { Length: > 0 } link) return await LinkSatisfied(c, link, ct);
        var states = States(c);
        if (states is null) return Missing<CommandResult>("states");
        if (c.Items is null) return NoIndex();
        var items = new ItemReads(c.Items);
        var chain = await Chain(c, items, Truthy(c.Inputs.GetValueOrDefault("ancestors")), ct);
        if (!chain.IsOk) return Outcome<CommandResult>.Fail(chain.Violation!);

        foreach (var holder in chain.Value!)
            foreach (var dep in Ids(holder.Fields.GetValueOrDefault(HierarchyFields.BlockedBy)))
            {
                var fetched = await items.Fetch(dep, ct);
                if (!fetched.IsOk) return Outcome<CommandResult>.Fail(fetched.Violation!);
                if (fetched.Value is not { } found)
                    return Outcome<CommandResult>.Fail("unknown-dependency", $"Item '{holder.Id}' is blocked by unknown item '{dep}'.");
                if (!states.Contains(found.State))
                    return Done(false, $"{holder.Id} is blocked by {dep}, which is in {found.State}; expected one of [{StateList(states)}]");
            }
        return Done(true);
    }

    private static async Task<Outcome<CommandResult>> LinkSatisfied(CommandContext c, string link, CancellationToken ct)
    {
        if (c.Inputs.GetValueOrDefault("satisfying") is not IReadOnlyDictionary<string, object?> satisfying) return Missing<CommandResult>("satisfying");
        if (c.Items is null) return NoIndex();
        var items = new ItemReads(c.Items);
        var chain = await Chain(c, items, Truthy(c.Inputs.GetValueOrDefault("ancestors")), ct);
        if (!chain.IsOk) return Outcome<CommandResult>.Fail(chain.Violation!);

        foreach (var holder in chain.Value!)
        {
            var relations = holder.Read<Relations>();
            if (!relations.IsOk) return Outcome<CommandResult>.Fail(relations.Violation!);
            foreach (var target in relations.Value!.Targets(link))
            {
                var fetched = await items.Fetch(target, ct);
                if (!fetched.IsOk) return Outcome<CommandResult>.Fail(fetched.Violation!);
                if (fetched.Value is not { } found)
                    return Outcome<CommandResult>.Fail("unknown-dependency", $"Item '{holder.Id}' links ({link}) to unknown item '{target}'.");
                var ok = Text(found.Fields, HierarchyFields.Type) is { } type
                    && satisfying.TryGetValue(type, out var list) && Ids(list).Contains(found.State, StringComparer.Ordinal);
                if (!ok)
                {
                    var from = holder.Id == c.Item.Id ? "" : $" of ancestor {holder.Id}";
                    return Outcome<CommandResult>.Fail(new Violation("link-unsatisfied", $"link \"{link}\"{from} to {target} is not satisfied ({target} is in {found.State}).") { Rules = [link] });
                }
            }
        }
        return Done(true);
    }

    // The item itself, then (when asked) each ancestor up the parent chain, read by id.
    private static async Task<Outcome<List<ItemSnapshot>>> Chain(CommandContext c, ItemReads items, bool ancestors, CancellationToken ct)
    {
        var chain = new List<ItemSnapshot> { c.Item };
        if (!ancestors) return new Outcome<List<ItemSnapshot>>.Ok(chain);

        var seen = new HashSet<string>(StringComparer.Ordinal) { c.Item.Id };
        var current = c.Item;
        while (Text(current.Fields, HierarchyFields.Parent) is { } parentId)
        {
            if (!seen.Add(parentId) || chain.Count > MaxDepth)
                return Outcome<List<ItemSnapshot>>.Fail("hierarchy-cycle", $"Parent chain of '{c.Item.Id}' loops or exceeds {MaxDepth} levels at '{parentId}'.");
            var fetched = await items.Fetch(parentId, ct);
            if (!fetched.IsOk) return Outcome<List<ItemSnapshot>>.Fail(fetched.Violation!);
            if (fetched.Value is not { } parent)
                return Outcome<List<ItemSnapshot>>.Fail("unknown-parent", $"Parent '{parentId}' of '{current.Id}' does not exist.");
            chain.Add(parent);
            current = parent;
        }
        return new Outcome<List<ItemSnapshot>>.Ok(chain);
    }

    private static Outcome<WriteOp[]> EmitToItem(CommandContext c)
    {
        var item = Text(c.Inputs, "item");
        if (item is null) return Missing<WriteOp[]>("item");
        var name = Text(c.Inputs, "event");
        if (name is null) return Missing<WriteOp[]>("event");
        return new Outcome<WriteOp[]>.Ok([new EmitTo(item, name, Data(c))]);
    }

    private static Outcome<WriteOp[]> EmitToParent(CommandContext c)
    {
        var name = Text(c.Inputs, "event");
        if (name is null) return Missing<WriteOp[]>("event");
        var parent = Text(c.Item.Fields, HierarchyFields.Parent);
        return parent is null
            ? Outcome<WriteOp[]>.Fail("no-parent", $"Item '{c.Item.Id}' has no parent.")
            : new Outcome<WriteOp[]>.Ok([new EmitTo(parent, name, Data(c))]);
    }

    private static Outcome<CommandResult> NoIndex() =>
        Outcome<CommandResult>.Fail("no-item-index", "Command needs an item index; the context has none.");

    private static IReadOnlyDictionary<string, object?> Data(CommandContext c) =>
        c.Inputs.GetValueOrDefault("data") as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();

    private static HashSet<string>? States(CommandContext c)
    {
        if (!c.Inputs.TryGetValue("states", out var raw) || raw is null) return null;
        var ids = raw is string s ? s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : Ids(raw);
        return new HashSet<string>(ids, StringComparer.Ordinal);
    }

    private static IEnumerable<string> Ids(object? raw) => raw switch
    {
        null => [],
        string s => string.IsNullOrWhiteSpace(s) ? [] : [s],
        IEnumerable e => e.Cast<object?>().Select(Str).OfType<string>().Where(s => s.Length > 0),
        _ => [Str(raw)!],
    };

    private static bool Truthy(object? v) => v switch
    {
        bool b => b,
        string s => bool.TryParse(s, out var b) && b,
        _ => false,
    };

    private static string? Str(object? v) => v is null ? null : Convert.ToString(v, CultureInfo.InvariantCulture);

    private static string? Text(IReadOnlyDictionary<string, object?> map, string name) =>
        map.TryGetValue(name, out var v) && Str(v) is { Length: > 0 } s ? s : null;

    private static Outcome<CommandResult> Done(bool b, string? why = null) => new Outcome<CommandResult>.Ok(new CommandResult(b, why));

    private static Outcome<T> Missing<T>(string name) => Outcome<T>.Fail("missing-input", $"Missing input '{name}'.");

    private static CommandSpec Reader(string name, Func<CommandContext, CancellationToken, Task<Outcome<CommandResult>>> run) =>
        new(name, Effect.Reads, null, run);

    private static CommandSpec Writer(string name, Func<CommandContext, Outcome<WriteOp[]>> build) =>
        new(name, Effect.Writes, null, (c, _) =>
        {
            var ops = build(c);
            if (!ops.IsOk) return Task.FromResult(Outcome<CommandResult>.Fail(ops.Violation!));
            foreach (var op in ops.Value!) c.Writes.Add(op);
            return Task.FromResult<Outcome<CommandResult>>(new Outcome<CommandResult>.Ok(new CommandResult(null)));
        });
}
