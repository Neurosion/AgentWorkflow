using System.Collections;
using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Cross-item effects as events: the source emits an effect event to each target, the target's generated system action applies it.
//   emit-effect(target[, types, states, set, record, fire, named, output])  Writes  target = self|children|siblings|parent|related (needs relation); types/states/named filter;
//                                                    each set value and the record are JsonLogic, evaluated at the source per target. Event `effect`, or `effect-fire` (data fire = the target's trigger) when fire is set.
//                                                    `set` cannot write status: a move goes through fire.
//   apply-effect([set, record, ref])                Writes  set: assignee/priority/other -> field; record: {kind, outcome?, note?} unless an open
//                                                    record of the same kind+ref stands; never touches the lease (a fire target releases in its own action)
public sealed class EffectCommands(IClock clock) : ICommandSource
{
    public const string EventName = "effect";
    public const string FireEventName = "effect-fire";

    public IEnumerable<CommandSpec> Specs() =>
    [
        new("emit-effect", Effect.Writes, null, Emit),
        new("apply-effect", Effect.Writes, null, (c, _) => Task.FromResult(Apply(c))),
    ];

    private static async Task<Outcome<CommandResult>> Emit(CommandContext c, CancellationToken ct)
    {
        var target = Text(c.Inputs, "target");
        if (target is null) return Missing("target");
        if (c.Items is null) return Outcome<CommandResult>.Fail("no-item-index", "Command needs an item index; the context has none.");

        var parentId = Text(c.Item.Fields, HierarchyFields.Parent);
        var kids = await Children(c.Items, c.Item.Id, ct);
        var sibs = parentId is null ? [] : (await Children(c.Items, parentId, ct)).Where(i => i.Id != c.Item.Id).ToList();
        ItemSnapshot? parent = null;
        if (parentId is not null && (target == "parent" || Mentions(c.Inputs.GetValueOrDefault("set"), "parent") || Mentions(c.Inputs.GetValueOrDefault("record"), "parent")))
        {
            var fetched = await ItemLookup.Fetch(c.Items, parentId, ct);
            if (!fetched.IsOk) return Outcome<CommandResult>.Fail(fetched.Violation!);
            parent = fetched.Value;
        }

        IEnumerable<ItemSnapshot> picked;
        switch (target)
        {
            case "self": picked = [c.Item]; break;
            case "children": picked = kids; break;
            case "siblings": picked = sibs; break;
            case "parent":
                if (parentId is null) { picked = []; break; }
                if (parent is null) return Outcome<CommandResult>.Fail("unknown-parent", $"Parent '{parentId}' of '{c.Item.Id}' does not exist.");
                picked = [parent];
                break;
            case "related":
                // Items this one links to by `relation`, plus items that link to it (links are stored on the source only).
                if (Text(c.Inputs, "relation") is not { } kind) return Missing("relation");
                var forward = c.Item.Read<Relations>();
                if (!forward.IsOk) return Outcome<CommandResult>.Fail(forward.Violation!);
                var outgoing = forward.Value!.Targets(kind);
                picked = (await c.Items.Find(new ItemFilter(), ct)).Where(i => i.Id != c.Item.Id
                    && (outgoing.Contains(i.Id) || i.Read<Relations>() is { IsOk: true } rel && rel.Value!.Targets(kind).Contains(c.Item.Id)));
                break;
            default:
                return Outcome<CommandResult>.Fail("invalid-target", $"Unknown effect target '{target}'; use self, children, siblings, parent or related.");
        }

        var types = List(c.Inputs.GetValueOrDefault("types"));
        var states = List(c.Inputs.GetValueOrDefault("states"));
        // `named` present (even empty) narrows the targets to those ids.
        var named = c.Inputs.TryGetValue("named", out var rawNamed) ? List(rawNamed) : null;
        var kidSummaries = kids.Select(Summary).ToList();
        var sibSummaries = sibs.Select(Summary).ToList();
        foreach (var item in picked.OrderBy(i => i.Id, StringComparer.Ordinal))
        {
            if (types.Count > 0 && !types.Contains(Text(item.Fields, HierarchyFields.Type) ?? "")) continue;
            if (states.Count > 0 && !states.Contains(item.State)) continue;
            if (named is not null && !named.Contains(item.Id)) continue;
            var roots = new Dictionary<string, object?>
            {
                ["item"] = Summary(c.Item),
                ["target"] = Summary(item),
                ["parent"] = parent is null ? null : Summary(parent),
                ["children"] = kidSummaries,
                ["siblings"] = sibSummaries,
                ["output"] = c.Inputs.GetValueOrDefault("output"),
            };
            var set = new Dictionary<string, object?>();
            var fire = Text(c.Inputs, "fire");
            if (c.Inputs.GetValueOrDefault("set") is IReadOnlyDictionary<string, object?> rawSet)
                foreach (var (name, expr) in rawSet)
                {
                    if (name == "status") return Outcome<CommandResult>.Fail("invalid-effect", "Effect 'set' cannot write 'status'; use fire.");
                    var value = JsonLogic.Eval(expr, roots);
                    if (!value.IsOk) return Outcome<CommandResult>.Fail(value.Violation!);
                    set[name] = value.Value;
                }
            var record = JsonLogic.Eval(c.Inputs.GetValueOrDefault("record"), roots);
            if (!record.IsOk) return Outcome<CommandResult>.Fail(record.Violation!);
            var data = new Dictionary<string, object?>
            {
                ["set"] = set,
                ["record"] = record.Value,
                ["ref"] = c.Item.Id,
            };
            if (fire is not null) data["fire"] = fire;
            c.Writes.Add(new EmitTo(item.Id, fire is null ? EventName : FireEventName, data));
        }
        return Ok();
    }

    private static async Task<List<ItemSnapshot>> Children(IItemIndex index, string parentId, CancellationToken ct) =>
        [.. await index.Find(new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Parent] = parentId }), ct)];

    private static bool Mentions(object? expr, string root) => expr switch
    {
        string s => s == root || s.StartsWith(root + ".", StringComparison.Ordinal),
        IReadOnlyDictionary<string, object?> m => m.Values.Any(v => Mentions(v, root)),
        IEnumerable e and not string => e.Cast<object?>().Any(v => Mentions(v, root)),
        _ => false,
    };

    // The item's own fields plus the identity keys a JsonLogic `var` can read.
    private static IReadOnlyDictionary<string, object?> Summary(ItemSnapshot item)
    {
        var map = new Dictionary<string, object?>(item.Fields) { ["id"] = item.Id, ["state"] = item.State, ["status"] = item.State };
        map["assignee"] = item.Fields.GetValueOrDefault(LeaseFields.Assignee);
        return map;
    }

    private Outcome<CommandResult> Apply(CommandContext c)
    {
        if (c.Inputs.GetValueOrDefault("set") is IReadOnlyDictionary<string, object?> set)
            foreach (var (name, value) in set)
                c.Writes.Add(new SetField(name == "assignee" ? LeaseFields.Assignee : name, value));

        if (c.Inputs.GetValueOrDefault("record") is { } record)
        {
            var map = record as IReadOnlyDictionary<string, object?>;
            var kind = map is null ? Convert.ToString(record, CultureInfo.InvariantCulture) : Text(map, "kind");
            if (string.IsNullOrEmpty(kind)) return Outcome<CommandResult>.Fail("invalid-effect", "Effect 'record' needs a kind.");
            var all = c.Item.Read<Activities>();
            if (!all.IsOk) return Outcome<CommandResult>.Fail(all.Violation!);
            var reference = Text(c.Inputs, "ref");
            // Re-firing adds nothing while an open record of the same kind and ref stands.
            if (!all.Value!.Items.Any(a => !a.IsResolved && a.Kind == kind && a.Ref == reference))
                c.Writes.Add(Facets.Set(all.Value.Append(new(kind, map is null ? "recorded" : Text(map, "outcome") ?? "recorded", map is null ? null : Text(map, "note"), c.Actor, clock.UtcNow, null, reference))));
        }

        return Ok();
    }

    private static List<string> List(object? raw) => raw switch
    {
        null => [],
        string s => s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList(),
        IEnumerable e => e.Cast<object?>().Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)).OfType<string>().ToList(),
        _ => [],
    };

    private static string? Text(IReadOnlyDictionary<string, object?> map, string name) =>
        map.TryGetValue(name, out var v) && Convert.ToString(v, CultureInfo.InvariantCulture) is { Length: > 0 } s ? s : null;

    private static Outcome<CommandResult> Ok() => new Outcome<CommandResult>.Ok(new CommandResult(null));

    private static Outcome<CommandResult> Missing(string name) => Outcome<CommandResult>.Fail("missing-input", $"Missing input '{name}'.");
}
