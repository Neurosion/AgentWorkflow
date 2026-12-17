using System.Globalization;
using static AgentWorkflow.Core.Commands.OutputValues;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// write-parts(output, binds): writes the item's parts from a submitted output. The loader lowers a move's bound schema properties
// to `binds`: [{property, part, mode, op, by?, existing?, key?, mint?: {key, prefix, shorthand?}, link?}].
// A property absent from the output (or null) writes nothing. Operators are generic and name no part:
//   set        the value as given
//   concat     the current entries, then the given ones
//   union      the current entries, then each given one not already present
//   upsert-by  each given entry replaces the current one with the same `by` value, else is appended (`existing`: refused instead)
//   replace-by the given entries become the part; one with a `by` value must name a current entry (`existing`), an unkeyed one is minted;
//              current entries not given are dropped
// mint: an entry without the key gets <prefix><n>, n above every number the part holds or the input names, so none is reused;
// with a shorthand, a string entry s is {<shorthand>: s}. key: entries are identified by it, so a key used twice is refused.
// `link` stores the ids in the `links` map under that kind, each id an existing item. The planner validates every written part
// afterwards.
// Failures are `invalid-edit`; an upsert of an unknown key is `unknown-id`. A strict replace-by (`existing`) on a mint part also accepts a key
// numbered at or below the part's high-water (a removed id restored); above it the id was never held and is `unknown-id`.
public sealed partial class OutputWriteCommands
{
    public const string WritePartsCommand = "write-parts";

    // Fields a write-parts call can write: each bind's part, or the links map for a link part. The loader reads this.
    public static IEnumerable<string> Written(CommandCall call) =>
        List(call.Inputs?.GetValueOrDefault("binds"))?.Select(b =>
            TryGet(b, "link", out var l) && l is not null ? Relations.Key
            : TryGet(b, "part", out var p) ? Text(p) : "").Where(n => n.Length > 0).Distinct() ?? [];

    private static async Task<Outcome<CommandResult>> WriteParts(CommandContext c, CancellationToken ct)
    {
        var output = c.Inputs.GetValueOrDefault("output");
        if (List(c.Inputs.GetValueOrDefault("binds")) is not { } binds) return Missing<CommandResult>("binds");
        if (!IsMap(output)) return Done(null);
        var changed = new Dictionary<string, object?>(StringComparer.Ordinal);
        object? Current(string field) => changed.TryGetValue(field, out var v) ? v : c.Item.Fields.GetValueOrDefault(field);
        var known = new HashSet<string>(StringComparer.Ordinal);
        var highWater = (Map(Current(SystemParts.Minted)) ?? []).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var raised = false;
        foreach (var bind in binds)
        {
            var property = Field(bind, "property") ?? "";
            if (!TryGet(output, property, out var value) || value is null) continue;
            if (Field(bind, "link") is { } kind)
            {
                var relations = Relations.Decode(Current(Relations.Key));
                if (!relations.IsOk) return Outcome<CommandResult>.Fail(relations.Violation!);
                var current = relations.Value!.Targets(kind).Cast<object?>().ToList();
                var linked = Apply(bind, property, current, value);
                if (!linked.IsOk) return Outcome<CommandResult>.Fail(linked.Violation!);
                var ids = List(linked.Value)!.Select(Text).ToList();
                if (c.Items is null) return NoIndex();
                foreach (var id in ids)
                {
                    if (!known.Add(id)) continue;
                    var fetched = await ItemLookup.Fetch(c.Items, id, ct);
                    if (!fetched.IsOk) return Outcome<CommandResult>.Fail(fetched.Violation!);
                    if (fetched.Value is null)
                        return Outcome<CommandResult>.Fail("not-found", $"'{property}': item '{id}' does not exist.");
                }
                var byKind = relations.Value.ByKind.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                byKind[kind] = ids;
                changed[Relations.Key] = Relations.Encode(new Relations(byKind));
                continue;
            }
            var part = Field(bind, "part") ?? property;
            var floor = MintedFloor(highWater.GetValueOrDefault(part));
            var top = floor;
            var written = Apply(bind, property, Current(part), value, floor, m => top = m);
            if (!written.IsOk) return Outcome<CommandResult>.Fail(written.Violation!);
            changed[part] = written.Value;
            if (top > floor)
            {
                highWater[part] = (long)top;
                raised = true;
            }
        }
        if (raised) changed[SystemParts.Minted] = highWater;
        foreach (var (field, value) in changed) c.Writes.Add(new SetField(field, value));
        return Done(null);
    }

    // The stored high-water value of a part (0 when absent or unreadable).
    internal static int MintedFloor(object? held) =>
        held is not null
        && long.TryParse(Convert.ToString(held, CultureInfo.InvariantCulture), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? (int)n : 0;

    // The `minted` field to write after a mint reached `top` for the part, or null when the high-water did not rise.
    internal static Dictionary<string, object?>? RaisedMinted(object? stored, string part, int floor, int top)
    {
        if (top <= floor) return null;
        var map = (Map(stored) ?? []).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        map[part] = (long)top;
        return map;
    }

    // minted: the highest number ever held or minted for the part (`floor`); onMint reports the new high-water after a mint.
    internal static Outcome<object?> Apply(object? bind, string property, object? current, object? value, int floor = 0, Action<int>? onMint = null)
    {
        var op = Field(bind, "op") ?? PartOperator.Set;
        TryGet(bind, "mint", out var mint);
        if (op == PartOperator.Set && mint is null) return new Outcome<object?>.Ok(value);
        if (List(value) is not { } given) return Refused($"'{property}' must be a list.");
        var shorthand = Field(mint, "shorthand");
        var entries = given.Select(e => shorthand is not null && e is string s ? new Dictionary<string, object?>(StringComparer.Ordinal) { [shorthand] = s } : e).ToList();
        var existing = List(current) ?? [];
        if (op == PartOperator.ReplaceBy && TryGet(bind, "existing", out var strictReplace) && strictReplace is true)
        {
            var replaceBy = Field(bind, "by") ?? "";
            var held = mint is null ? 0 : Math.Max(floor, existing.Select(e => MintedNumber(e, Field(mint, "key")!, Field(mint, "prefix")!)).DefaultIfEmpty(0).Max());
            foreach (var entry in entries)
                if (IsMap(entry) && Field(entry, replaceBy) is { } named && !existing.Any(r => Field(r, replaceBy) == named)
                    && !(mint is not null && Field(mint, "key") == replaceBy && MintedNumber(entry, replaceBy, Field(mint, "prefix")!) is var n && n > 0 && n <= held))
                    return Outcome<object?>.Fail("unknown-id", $"'{property}' has no entry '{named}'.");
        }
        if (mint is not null && op != PartOperator.Upsert && op != PartOperator.Except) entries = Mint(entries, existing, Field(mint, "key")!, Field(mint, "prefix")!, floor, onMint);
        List<object?> result;
        switch (op)
        {
            case PartOperator.Set:
            case PartOperator.ReplaceBy:
                result = entries;
                break;
            case PartOperator.Concat:
                result = [.. existing, .. entries];
                break;
            case PartOperator.Union:
                result = [.. existing];
                foreach (var e in entries)
                    if (!result.Any(x => Same(x, e))) result.Add(e);
                break;
            case PartOperator.Except:
                result = [.. existing.Where(x => !entries.Any(e => Same(x, e)))];
                break;
            case PartOperator.Upsert:
                var by = Field(bind, "by") ?? "";
                var strict = TryGet(bind, "existing", out var x) && x is true;
                result = [.. existing];
                for (var i = 0; i < entries.Count; i++)
                {
                    if (!IsMap(entries[i]) || Field(entries[i], by) is not { } id) return Refused($"'{property}'[{i}] needs '{by}'.");
                    var at = result.FindIndex(r => Field(r, by) == id);
                    if (at >= 0) result[at] = entries[i];
                    else if (strict) return Outcome<object?>.Fail("unknown-id", $"'{property}' has no entry '{id}'.");
                    else result.Add(entries[i]);
                }
                break;
            default:
                return Refused($"'{property}': unknown operator '{op}'.");
        }
        if (Field(bind, "key") is { } key
            && result.Select(r => Field(r, key)).Where(k => k is not null).GroupBy(k => k).FirstOrDefault(g => g.Count() > 1) is { } twice)
            return Refused($"'{property}' names {key} '{twice.Key}' twice.");
        return new Outcome<object?>.Ok(result);
    }

    // Entries without the key get <prefix><n>; n starts above the highest number among the current entries, the given ones and the part's high-water.
    private static List<object?> Mint(List<object?> entries, List<object?> existing, string key, string prefix, int minted, Action<int>? onMint)
    {
        var floor = existing.Concat(entries).Select(e => MintedNumber(e, key, prefix)).Append(minted).Max();
        var result = entries.Select(e =>
        {
            if (!IsMap(e) || Field(e, key) is not null) return e;
            var made = new Dictionary<string, object?>(StringComparer.Ordinal) { [key] = prefix + (++floor).ToString(CultureInfo.InvariantCulture) };
            foreach (var (k, v) in Map(e)!) if (k != key) made[k] = v;
            return (object?)made;
        }).ToList();
        onMint?.Invoke(floor);
        return result;
    }

    // The n of an entry whose key is exactly <prefix><n> (n canonical: no sign, no leading zero), else 0.
    private static int MintedNumber(object? entry, string key, string prefix) =>
        Field(entry, key) is { } k && k.StartsWith(prefix, StringComparison.Ordinal) && k.Length > prefix.Length
        && int.TryParse(k.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
        && k == prefix + n.ToString(CultureInfo.InvariantCulture) ? n : 0;

    private static Outcome<object?> Refused(string message) => Outcome<object?>.Fail("invalid-edit", message);
}
