using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

public sealed record CreateResult(string Id, FireResult Fired);

// Root item creation: the host-facing side of a type's `create:` key. Allocates the id from the type's `root` rule, then fires the
// `create` event; the engine makes the item (CreateItem through the plan, a placeholder moved to the initial state by the type's
// create action), so role check, guards and output validation are the normal action rules and the whole cascade is one plan.
// Ids are "<prefix><n>", n zero-padded to the width. n comes from the store's IIdCounter (one past both the counter and the highest
// number now in the store), so a deleted id is never handed out again. Without a counter n is one past the highest number in the
// store, and a deleted top number can be reused. A lost race on the id (`item-exists`) retries.
// A refused create spends no number: when the engine can preview, the event is planned first under the next number without taking it
// (the role check, guards and output schema all run in planning), and the counter moves only for a create that will be written.
// A create that fails after planning (a store write rolled back at apply) gives its number back (IIdCounter.Release), so the next
// create gets the same number. One case still spends it: another create took a later number in between; the gap stays.
public sealed class ItemCreation(IFireEngine engine, IItemIndex index, IReadOnlyDictionary<string, RootIdRule> rules, IIdCounter? counter = null)
{
    private const int Attempts = 5;

    public async Task<Outcome<CreateResult>> Create(
        string type, string role, string actor, IReadOnlyDictionary<string, object?>? output = null, CancellationToken ct = default)
    {
        if (!rules.TryGetValue(type, out var rule))
            return Outcome<CreateResult>.Fail("not-creatable", $"Type '{type}' has no 'create:'.");
        var data = new Dictionary<string, object?> { ["type"] = type, ["actor"] = actor };
        if (output is not null) data["output"] = output;

        if (engine is IPreviewEngine preview)
        {
            var peek = await Preview(preview, rule, type, role, data, ct);
            if (peek is not null) return Outcome<CreateResult>.Fail(peek);
        }

        Violation? last = null;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var next = await NextId(rule, ct);
            if (!next.IsOk) return Outcome<CreateResult>.Fail(next.Violation!);
            var (id, number) = next.Value;
            var fired = await engine.Fire(new Event(WorkflowEvents.Create, id, role, data), ct);
            if (fired.IsOk) return new Outcome<CreateResult>.Ok(new CreateResult(id, fired.Value!));
            last = fired.Violation!;
            if (last.Code == "item-exists") continue;
            // Best effort: a release that fails leaves the number spent, as before; the create's own violation is what the caller sees.
            // A read error is not proof the item is absent: the id stays spent rather than risk handing out one a note holds.
            if (counter is not null && await ItemLookup.Fetch(index, id, ct) is { IsOk: true, Value: null }) await counter.Release(rule.Prefix, number, ct);
            break;
        }
        return Outcome<CreateResult>.Fail(last!);
    }

    // The violation a create would be refused with, or null. An id clash on the stand-in number is not a refusal.
    private async Task<Violation?> Preview(IPreviewEngine preview, RootIdRule rule, string type, string role, Dictionary<string, object?> data, CancellationToken ct)
    {
        var standIn = Format(rule, await Highest(rule, ct) + 1);
        var planned = await preview.Preview(new Event(WorkflowEvents.Create, standIn, role, data), ct);
        return planned.IsOk || planned.Violation!.Code == "item-exists" ? null : planned.Violation;
    }

    private async Task<long> Highest(RootIdRule rule, CancellationToken ct)
    {
        long highest = 0;
        foreach (var item in await index.Find(new ItemFilter(), ct))
            if (item.Id.StartsWith(rule.Prefix, StringComparison.Ordinal)
                && long.TryParse(item.Id.AsSpan(rule.Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                highest = Math.Max(highest, n);
        return highest;
    }

    private static string Format(RootIdRule rule, long n) => rule.Prefix + n.ToString(CultureInfo.InvariantCulture).PadLeft(rule.Width, '0');

    private async Task<Outcome<(string Id, long Number)>> NextId(RootIdRule rule, CancellationToken ct)
    {
        var highest = await Highest(rule, ct);
        var next = highest + 1;
        if (counter is not null)
        {
            var counted = await counter.Next(rule.Prefix, highest, ct);
            if (!counted.IsOk) return Outcome<(string, long)>.Fail(counted.Violation!);
            next = counted.Value;
        }
        return new Outcome<(string, long)>.Ok((Format(rule, next), next));
    }
}
