using System.Globalization;
using static AgentWorkflow.Core.Commands.OutputValues;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// A review submit: `review` on an action's output.
//   review-valid(output, mode, covers?, key?, of?, criteria-constraints?)   Reads   output.outcome is clean or findings; findings, met,
//                                             unmet, unmet-reasons have the right shape; the count rule holds (findings needs one finding or
//                                             one unmet, clean needs none); met/unmet cover the `key` values of the `covers` part on the item
//                                             (of item) or its parent (none without covers); a type listed in `criteria-constraints`
//                                             ({type: [constraint]}, the constraints on the covered part) that the owner fails is that
//                                             constraint's Violation (`too-few-criteria` for minItems on criteria)
//   record-review(output, mode, type?, initials?, formats?)   Writes  appends a `review-pass` activity (outcome, note); mode child-items
//                                             files one child of `type` per finding and per unmet entry (title "<key>: <reason>"); mode
//                                             activity-records stores the findings (title, text) on the activity, an unmet entry as title key and text reason
// Finding sections are not supported.
public sealed partial class OutputWriteCommands
{
    public const string ReviewKind = "review-pass";

    private sealed record Review(string Outcome, string? Note, List<(string Title, string? Text, object? DependsOn)> Findings, List<string> Met, List<string> Unmet, object? Reasons);

    private static async Task<Outcome<CommandResult>> ReviewValid(CommandContext c, CancellationToken ct)
    {
        if (Field(c.Inputs, "mode") is not ("child-items" or "activity-records")) return Bad<CommandResult>("mode must be child-items or activity-records.");
        if (ParseReview(c) is not { } review) return Done(false);
        var target = await CriteriaTarget(c, ct);
        if (!target.IsOk) return Outcome<CommandResult>.Fail(target.Violation!);
        var criteria = target.Value!.Ids;
        if (await OwnerBreaks(c, target.Value, ct) is { } broken) return Outcome<CommandResult>.Fail(broken);
        if (OutputReview.Problems(criteria, review.Met, review.Unmet, review.Reasons).Count > 0) return Done(false);
        var count = review.Findings.Count + review.Unmet.Distinct().Count();
        return Done(review.Outcome == "findings" ? count > 0 : count == 0);
    }

    private async Task<Outcome<CommandResult>> RecordReview(CommandContext c, CancellationToken ct)
    {
        var mode = Field(c.Inputs, "mode");
        if (mode is not ("child-items" or "activity-records")) return Bad<CommandResult>("mode must be child-items or activity-records.");
        if (ParseReview(c) is not { } review) return Bad<CommandResult>("The review output is not valid.");
        var all = c.Item.Read<Activities>();
        if (!all.IsOk) return Outcome<CommandResult>.Fail(all.Violation!);

        var findings = review.Findings.Select(f => (f.Title, Text: f.Text ?? "", f.DependsOn)).ToList();
        foreach (var id in review.Unmet.Distinct())
        {
            var reason = TryGet(review.Reasons, id, out var r) ? Text(r) : "";
            findings.Add(mode == "child-items" ? ($"{id}: {reason}", reason, null) : (id, reason, null));
        }

        IReadOnlyList<ActivityFinding>? stored = null;
        if (mode == "child-items")
        {
            var made = await FileFindings(c, findings, ct);
            if (!made.IsOk) return made;
        }
        else if (findings.Count > 0) stored = findings.Select(f => new ActivityFinding(f.Title, f.Text)).ToList();

        c.Writes.Add(Facets.Set(all.Value!.Append(new(ReviewKind, review.Outcome, review.Note, c.Actor, clock.UtcNow, null, null, stored))));
        return Done(null);
    }

    private static async Task<Outcome<CommandResult>> FileFindings(CommandContext c, List<(string Title, string Text, object? DependsOn)> findings, CancellationToken ct)
    {
        if (findings.Count == 0) return Done(null);
        var type = Field(c.Inputs, "type");
        if (type is null) return Missing<CommandResult>("type");
        if (c.Inputs.GetValueOrDefault("initials") is not { } initials || !TryGet(initials, type, out var state) || state is null) return Missing<CommandResult>("initials");
        if (c.Items is null) return NoIndex();
        var parent = c.Item.Id;
        var prefix = parent + ".";
        var existing = await c.Items.Find(new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Parent] = parent }), ct);
        var next = existing.Select(i => i.Id.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(i.Id[prefix.Length..], CultureInfo.InvariantCulture, out var n) ? n : 0)
            .Append(0).Max() + 1;
        var format = c.Inputs.GetValueOrDefault("formats") is { } formats ? Field(formats, type) : null;
        var number = format is null ? 0 : IdFormat.Highest(format, parent, existing.Select(e => e.Id)) + 1;
        foreach (var f in findings)
        {
            var fields = new Dictionary<string, object?> { ["title"] = f.Title, [HierarchyFields.Type] = type, [HierarchyFields.Parent] = parent };
            if (f.DependsOn is not null) fields["depends-on"] = f.DependsOn;
            var id = format is null ? prefix + (next++).ToString(CultureInfo.InvariantCulture) : IdFormat.Make(format, parent, number++);
            c.Writes.Add(new CreateItem(id, Text(state), fields));
        }
        return Done(null);
    }

    private sealed record CriteriaOwner(List<string> Ids, string? Type, ItemSnapshot? Snapshot = null);

    // The constraints on the covered part for the owner's type, checked with the one constraint checker.
    private static async Task<Violation?> OwnerBreaks(CommandContext c, CriteriaOwner owner, CancellationToken ct)
    {
        if (owner.Type is null || owner.Snapshot is null || !c.Inputs.TryGetValue("criteria-constraints", out var map) || !TryGet(map, owner.Type, out var list)) return null;
        var constraints = List(list)?.Select(Constraints.FromTree).OfType<Constraint>().ToList() ?? [];
        return await Constraints.CheckAll(constraints, owner.Snapshot, c.Items, ct, OutputSchema.Failures);
    }

    // The covered part's keys and the type of the item (of item, the default) or of its parent; none without covers or a parent.
    private static async Task<Outcome<CriteriaOwner>> CriteriaTarget(CommandContext c, CancellationToken ct)
    {
        if (Field(c.Inputs, "covers") is not { } covers) return new Outcome<CriteriaOwner>.Ok(new([], null));
        var key = Field(c.Inputs, "key") ?? "";
        var snapshot = c.Item;
        if (Field(c.Inputs, "of") == "parent")
        {
            if (c.Items is null) return Outcome<CriteriaOwner>.Fail("no-item-index", "Command needs an item index; the context has none.");
            var parentId = Field(c.Item.Fields, HierarchyFields.Parent);
            var fetched = parentId is null ? Outcome.Ok<ItemSnapshot?>(null) : await ItemLookup.Fetch(c.Items, parentId, ct);
            if (!fetched.IsOk) return Outcome<CriteriaOwner>.Fail(fetched.Violation!);
            var parent = fetched.Value;
            if (parent is null) return new Outcome<CriteriaOwner>.Ok(new([], null));
            snapshot = parent;
        }
        var raw = snapshot.Fields.GetValueOrDefault(covers);
        if (raw is not null && List(raw) is null) return Outcome<CriteriaOwner>.Fail("invalid-part", $"Part '{covers}' must be a list.");
        var ids = (List(raw) ?? []).Select(e => Field(e, key)).OfType<string>().ToList();
        return new Outcome<CriteriaOwner>.Ok(new(ids, Field(snapshot.Fields, HierarchyFields.Type), snapshot));
    }

    // Null when the output is malformed.
    private static Review? ParseReview(CommandContext c)
    {
        var mode = Field(c.Inputs, "mode");
        var output = c.Inputs.GetValueOrDefault("output");
        if (!IsMap(output)) return null;
        var outcome = Field(output, "outcome");
        if (outcome is not ("clean" or "findings")) return null;
        var findings = new List<(string, string?, object?)>();
        if (TryGet(output, "findings", out var raw) && raw is not null)
        {
            if (List(raw) is not { } list) return null;
            foreach (var f in list)
            {
                if (!IsMap(f) || Field(f, "title") is not { } title || string.IsNullOrWhiteSpace(title)) return null;
                if (TryGet(f, "sections", out var sections) && sections is not null) return null;
                TryGet(f, "depends-on", out var deps);
                string? text = null;
                if (mode == "activity-records")
                {
                    text = Field(f, "text");
                    if (string.IsNullOrWhiteSpace(text) || deps is not null) return null;
                }
                findings.Add((title.Trim(), text, deps));
            }
        }
        var met = Ids(output, OutputReview.Met);
        var unmet = Ids(output, OutputReview.Unmet);
        if (met is null || unmet is null) return null;
        TryGet(output, OutputReview.UnmetReasons, out var reasons);
        if (reasons is not null && !IsMap(reasons)) return null;
        return new Review(outcome, Field(output, "note"), findings, met, unmet, reasons);
    }

    private static List<string>? Ids(object? output, string key) =>
        !TryGet(output, key, out var v) || v is null ? [] : List(v)?.Select(Text).ToList();

    // link-targets-valid(output, property, links, same-parent, satisfiable, blocked)   Reads
    // For every entry of output.<property> and every link field named in `links`: with same-parent the target is a child of the item or
    // "<item>.<key>" of a keyed entry in this submit; with satisfiable the target's state is not in blocked[<its type>].
    private static async Task<Outcome<CommandResult>> LinkTargetsValid(CommandContext c, CancellationToken ct)
    {
        var links = Kinds(c, "links");
        if (links is null) return Missing<CommandResult>("links");
        var sameParent = Field(c.Inputs, "same-parent")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;
        var satisfiable = Field(c.Inputs, "satisfiable")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;
        if (Field(c.Inputs, "property") is not { } property) return Missing<CommandResult>("property");
        if (!Entries(c, property, out var entries, out var bad)) return Bad<CommandResult>(bad!);
        var wanted = new List<string>();
        foreach (var entry in entries.Where(IsMap))
            foreach (var link in links)
                if (TryGet(entry, link, out var v) && v is not null) wanted.AddRange(Names(v) ?? []);
        if (wanted.Count == 0) return Done(true);
        if (c.Items is null) return NoIndex();

        var prefix = c.Item.Id + ".";
        var local = entries.Where(IsMap).Select(e => Field(e, "key")).Where(k => k is not null).Select(k => prefix + k).ToHashSet(StringComparer.Ordinal);
        foreach (var target in wanted)
        {
            if (local.Contains(target)) continue;
            var fetched = await ItemLookup.Fetch(c.Items, target, ct);
            if (!fetched.IsOk) return Outcome<CommandResult>.Fail(fetched.Violation!);
            var found = fetched.Value;
            if (sameParent && (found is null || Field(found.Fields, HierarchyFields.Parent) != c.Item.Id)) return Done(false);
            if (satisfiable && found is not null && c.Inputs.GetValueOrDefault("blocked") is { } blocked
                && TryGet(blocked, Field(found.Fields, HierarchyFields.Type) ?? "", out var states) && (Names(states) ?? []).Contains(found.State)) return Done(false);
        }
        return Done(true);
    }
}
