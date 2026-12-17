using System.Globalization;
using static AgentWorkflow.Core.Commands.OutputValues;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Submit-output keys that write beyond the item's own sections; the loader lowers `output:` keys onto these.
//   write-parts(output, binds)                Writes  writes the bound parts; see OutputPartCommands.cs
//   record-activities(output, kinds)          Writes  appends output.activities [{kind, outcome, note?}]; a kind outside `kinds` is refused
//   ids-are-children(output, name)            Reads   every id in output[name] is a child of the item
//   file-children(output, property, types, initials, formats?, links?, binds?, require?, terminals?)
//                                             Writes  creates output.<property> [{key?, type, title, ...}] under the item, in the type's initial state;
//                                             an entry property a bind names goes through that part's writer (as write-parts), the rest is copied.
//                                             An entry holding a system field (`id` among them) is refused: a filed child changes through its own move;
//                                             `require` refuses a submit that leaves one of its types with no child outside that type's `terminals` states
// A keyed entry gets id "<parent>.<key>"; an unkeyed one the next free "<parent>.<n>"; a type with an `id-format` numbers its entries by the format (a key then only names the entry for links in the same submit). "@key" links and "{@key}" markers are not supported.
public sealed partial class OutputWriteCommands(IClock clock) : ICommandSource
{
    public IEnumerable<CommandSpec> Specs() =>
    [
        new("record-activities", Effect.Writes, null, (c, _) => Task.FromResult(RecordActivities(c)), [FacetRequirement.Of<Activities>()]),
        new("ids-are-children", Effect.Reads, null, IdsAreChildren),
        new("file-children", Effect.Writes, null, FileChildren),
        new("link-targets-valid", Effect.Reads, null, LinkTargetsValid),
        new("review-valid", Effect.Reads, null, ReviewValid),
        new("record-review", Effect.Writes, null, RecordReview, [FacetRequirement.Of<Activities>()]),
        new(WritePartsCommand, Effect.Writes, null, WriteParts),
    ];

    private Outcome<CommandResult> RecordActivities(CommandContext c)
    {
        var kinds = Kinds(c);
        if (kinds is null) return Missing<CommandResult>("kinds");
        if (!Entries(c, "activities", out var entries, out var bad)) return Bad<CommandResult>(bad!);
        if (entries.Count == 0) return Done(null);
        var all = c.Item.Read<Activities>();
        if (!all.IsOk) return Outcome<CommandResult>.Fail(all.Violation!);
        var activities = all.Value!;
        for (var i = 0; i < entries.Count; i++)
        {
            if (!IsMap(entries[i])) return Bad<CommandResult>($"activities[{i}] must be an object.");
            var kind = Field(entries[i], "kind");
            var outcome = Field(entries[i], "outcome");
            if (kind is null || !kinds.Contains(kind)) return Bad<CommandResult>($"activities[{i}].kind '{kind}' is not one of: {string.Join(", ", kinds)}.");
            if (outcome is null) return Bad<CommandResult>($"activities[{i}] has no outcome.");
            activities = activities.Append(new(kind, outcome, Field(entries[i], "note"), c.Actor, clock.UtcNow, null, null));
        }
        c.Writes.Add(Facets.Set(activities));
        return Done(null);
    }

    private static async Task<Outcome<CommandResult>> IdsAreChildren(CommandContext c, CancellationToken ct)
    {
        if (Field(c.Inputs, "name") is not { } name) return Missing<CommandResult>("name");
        var output = c.Inputs.GetValueOrDefault("output");
        if (!IsMap(output) || !TryGet(output, name, out var raw) || raw is null) return Done(true);
        if (Names(raw) is not { } ids) return Done(false);
        if (c.Items is null) return NoIndex();
        var kids = (await c.Items.Find(new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Parent] = c.Item.Id }), ct))
            .Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        return Done(ids.All(kids.Contains));
    }

    private static async Task<Outcome<CommandResult>> FileChildren(CommandContext c, CancellationToken ct)
    {
        var types = Kinds(c, "types");
        if (types is null) return Missing<CommandResult>("types");
        if (c.Inputs.GetValueOrDefault("initials") is not { } initials || !IsMap(initials)) return Missing<CommandResult>("initials");
        if (Field(c.Inputs, "property") is not { } property) return Missing<CommandResult>("property");
        if (!Entries(c, property, out var entries, out var bad)) return Bad<CommandResult>(bad!);
        var required = Kinds(c, "require") ?? [];
        if (entries.Count == 0 && required.Count == 0) return Done(null);
        if (c.Items is null) return NoIndex();
        var binds = List(c.Inputs.GetValueOrDefault("binds")) ?? [];

        var parent = c.Item.Id;
        var prefix = parent + ".";
        var existing = await c.Items.Find(new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Parent] = parent }), ct);
        var next = existing.Select(i => i.Id.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(i.Id[prefix.Length..], CultureInfo.InvariantCulture, out var n) ? n : 0)
            .Append(0).Max() + 1;
        var formats = c.Inputs.GetValueOrDefault("formats");
        var counters = new Dictionary<string, long>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var made = new List<(string Id, string State, Dictionary<string, object?> Fields)>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!IsMap(entry)) return Bad<CommandResult>($"{property}[{i}] must be an object.");
            foreach (var name in SystemParts.Names.Where(n => n != HierarchyFields.Type))
                if (TryGet(entry, name, out _)) return Bad<CommandResult>($"{property}[{i}]: '{name}' is a system field; an entry cannot set it. A filed child changes through its own move.");
            var type = Field(entry, "type");
            if (type is null || !types.Contains(type)) return Bad<CommandResult>($"{property}[{i}].type '{type}' is not one of: {string.Join(", ", types)}.");
            if (Field(entry, "title") is not { } title || string.IsNullOrWhiteSpace(title)) return Bad<CommandResult>($"{property}[{i}] has no title.");
            if (Field(entry, "parent") is not null) return Bad<CommandResult>($"{property}[{i}]: parent is not supported.");

            var key = Field(entry, "key");
            if (key is not null)
            {
                if (!ValidKey(key)) return Outcome<CommandResult>.Fail("invalid-key", $"{property}[{i}].key '{key}' must start with a letter and use letters, digits, '-' or '_' (64 at most).");
                if (!keys.Add(key)) return Outcome<CommandResult>.Fail("duplicate-key", $"{property}[{i}].key '{key}' is used twice.");
            }

            // A type with an `id-format` numbers its children by the format; a key is then only a name other entries of this submit link to.
            string id;
            if (formats is not null && Field(formats, type) is { } format)
            {
                if (!counters.TryGetValue(format, out var n)) n = IdFormat.Highest(format, parent, existing.Select(e => e.Id)) + 1;
                id = IdFormat.Make(format, parent, n);
                counters[format] = n + 1;
                if (key is not null) aliases[prefix + key] = id;
            }
            else id = key is not null ? prefix + key : prefix + (next++).ToString(CultureInfo.InvariantCulture);

            var fields = Map(entry)!.Where(e => e.Key is not ("key" or "type")).ToDictionary(e => e.Key, e => e.Value);
            fields[HierarchyFields.Type] = type;
            fields[HierarchyFields.Parent] = parent;
            foreach (var bind in binds)
            {
                var name = Field(bind, "property") ?? "";
                if (!fields.TryGetValue(name, out var raw) || raw is null) continue;
                var written = Apply(bind, $"{property}[{i}].{name}", null, raw);
                if (!written.IsOk) return Outcome<CommandResult>.Fail(written.Violation!);
                fields.Remove(name);
                if (Field(bind, "link") is { } kind)
                {
                    var byKind = fields.GetValueOrDefault(Relations.Key) is IReadOnlyDictionary<string, object?> m ? m.ToDictionary(p => p.Key, p => p.Value) : [];
                    byKind[kind] = written.Value;
                    fields[Relations.Key] = byKind;
                }
                else fields[Field(bind, "part") ?? name] = written.Value;
            }
            if (!TryGet(initials, type, out var state) || state is null) return Bad<CommandResult>($"No initial state for type '{type}'.");
            made.Add((id, Text(state), fields));
        }
        if (RequireOpen(c, property, existing, required, entries) is { } unmet) return unmet;
        var links = aliases.Count > 0 ? Kinds(c, "links") ?? [] : [];
        foreach (var (id, state, fields) in made)
        {
            Relinked(fields, links, aliases);
            c.Writes.Add(new CreateItem(id, state, fields));
        }
        return Done(null);
    }

    // `require`: every named type has an open child (not in its terminal states) once this submit lands: existing children plus new entries.
    private static Outcome<CommandResult>? RequireOpen(CommandContext c, string property, IReadOnlyList<ItemSnapshot> children, List<string> required, List<object?> entries)
    {
        if (required.Count == 0) return null;
        var terminals = c.Inputs.GetValueOrDefault("terminals");
        var added = entries.Where(IsMap).Select(e => Field(e, "type")).ToHashSet();
        List<string> Terminal(string type) => terminals is not null && TryGet(terminals, type, out var t) ? Names(t) ?? [] : [];
        var missing = required.Distinct().Where(type =>
            !added.Contains(type) && !children.Any(i => Field(i.Fields, HierarchyFields.Type) == type && !Terminal(type).Contains(i.State))).ToList();
        return missing.Count == 0 ? null
            : Outcome<CommandResult>.Fail("missing-open-child", $"{property}: needs an open child of each type; none open for: {string.Join(", ", missing)}.");
    }

    private static void Relinked(Dictionary<string, object?> fields, List<string> links, Dictionary<string, string> aliases)
    {
        foreach (var link in links)
            if (fields.TryGetValue(link, out var target) && target is not null) fields[link] = Relink(target, aliases);
        if (aliases.Count > 0 && fields.GetValueOrDefault(Relations.Key) is IReadOnlyDictionary<string, object?> byKind)
            fields[Relations.Key] = byKind.ToDictionary(p => p.Key, p => p.Value is null ? null : Relink(p.Value, aliases));
    }

    // A link to `<parent>.<key>` of an entry numbered by an `id-format` becomes the id that entry was given.
    private static object? Relink(object target, Dictionary<string, string> aliases) => target switch
    {
        string s => aliases.GetValueOrDefault(s, s),
        _ when List(target) is { } list => list.Select(v => v is string s ? aliases.GetValueOrDefault(s, s) : v).ToList(),
        _ => target,
    };

    private static bool ValidKey(string key) =>
        key.Length is > 0 and <= 64 && char.IsAsciiLetter(key[0]) && key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    // A missing key or null is an empty list; anything else must be a list.
    private static bool Entries(CommandContext c, string key, out List<object?> entries, out string? bad)
    {
        entries = [];
        bad = null;
        var output = c.Inputs.GetValueOrDefault("output");
        if (!IsMap(output) || !TryGet(output, key, out var raw) || raw is null) return true;
        if (List(raw) is not { } list) { bad = $"{key} must be a list."; return false; }
        entries = list;
        return true;
    }

    private static List<string>? Kinds(CommandContext c, string name = "kinds") =>
        c.Inputs.TryGetValue(name, out var v) ? Names(v) : null;

    private static string? Field(object? map, string name) =>
        map is not null && TryGet(map, name, out var v) && v is not null ? Text(v) : null;

    private static Outcome<CommandResult> Done(object? value) => new Outcome<CommandResult>.Ok(new CommandResult(value));

    private static Outcome<T> Missing<T>(string name) => Outcome<T>.Fail("missing-input", $"Missing input '{name}'.");

    private static Outcome<T> Bad<T>(string message) => Outcome<T>.Fail("invalid-input", message);

    private static Outcome<CommandResult> NoIndex() =>
        Outcome<CommandResult>.Fail("no-item-index", "Command needs an item index; the context has none.");
}
