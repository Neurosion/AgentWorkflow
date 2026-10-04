using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Submitting;

// What the workflow's link catalog lets a submit connect: declared type, source and target item types,
// cardinality and cycles. Targets that do not exist are RelationTargets' to report, so they are skipped here.
public static class LinkRules
{
    public const int DefaultWalkLimit = 1000;

    public static async Task<IReadOnlyList<Violation>> CheckAsync(
        WorkflowDefinition def, PlanReads items, IReadOnlyList<PlannedLink> links, CancellationToken ct, int walkLimit = DefaultWalkLimit)
    {
        var violations = new List<Violation>();
        var declared = new List<(PlannedLink Link, LinkTypeDefinition Type)>();

        foreach (var link in links)
        {
            if (def.Links.FirstOrDefault(l => l.Name == link.Kind.Value) is not { } type)
            {
                violations.Add(Refuse($"Link type '{link.Kind}' is not declared; declared: [{string.Join(", ", def.Links.Select(l => l.Name))}].", link));
                continue;
            }

            declared.Add((link, type));
            if (!type.Sources.Contains(link.SourceType))
            {
                violations.Add(Refuse($"Link '{type.Name}' cannot start from a '{link.SourceType}' item; allowed: [{string.Join(", ", type.Sources)}].", link));
            }

            if (await items.GetAsync(link.Target, ct) is { } target && !type.Targets.Contains(target.Type))
            {
                violations.Add(Refuse($"Link '{type.Name}' cannot end at a '{target.Type}' item; allowed: [{string.Join(", ", type.Targets)}].", link));
            }
        }

        violations.AddRange(await CardinalityAsync(declared, items, ct));
        violations.AddRange(await CyclesAsync(declared, items, walkLimit, ct));
        return violations;
    }

    private static Violation Refuse(string message, PlannedLink link) => new(ViolationCode.Rejected, message, link.Path);

    // An item with no id yet is one holder per output path; an existing one counts what it already stores.
    private static async Task<IEnumerable<Violation>> CardinalityAsync(
        List<(PlannedLink Link, LinkTypeDefinition Type)> declared, PlanReads items, CancellationToken ct)
    {
        var violations = new List<Violation>();
        foreach (var group in declared.Where(d => d.Type.Cardinality == LinkCardinality.One).GroupBy(d => (d.Type.Name, Holder: d.Link.Source?.Value ?? d.Link.Path)))
        {
            var targets = group.Select(d => d.Link.Target).ToList();
            if (group.First().Link.Source is { } source && await items.GetAsync(source, ct) is { } stored)
            {
                targets.AddRange(stored.Relations.Where(r => r.Kind.Value == group.Key.Name).Select(r => r.Target));
            }

            if (targets.Distinct().Count() > 1)
            {
                violations.Add(Refuse($"Link '{group.Key.Name}' takes one target; '{group.Key.Holder}' would hold {string.Join(", ", targets.Distinct())}.", group.First().Link));
            }
        }

        return violations;
    }

    // Adding source -> target closes a cycle when target already reaches source over stored and planned edges of that type.
    private static async Task<IEnumerable<Violation>> CyclesAsync(
        List<(PlannedLink Link, LinkTypeDefinition Type)> declared, PlanReads items, int walkLimit, CancellationToken ct)
    {
        var violations = new List<Violation>();
        foreach (var (link, type) in declared.Where(d => !d.Type.AllowsCycles && d.Link.Source is not null))
        {
            var source = link.Source!;
            var planned = declared.Where(d => d.Type.Name == type.Name && d.Link.Source is not null).ToLookup(d => d.Link.Source!, d => d.Link.Target);
            var seen = new HashSet<WorkItemId>();
            var pending = new Stack<WorkItemId>([link.Target]);
            var closes = false;
            var truncated = false;
            while (pending.Count > 0 && !closes && !truncated)
            {
                var at = pending.Pop();
                if (at.Equals(source))
                {
                    closes = true;
                }
                else if (seen.Add(at))
                {
                    truncated = seen.Count > walkLimit;
                    var stored = await items.GetAsync(at, ct) is { } item ? item.Relations.Where(r => r.Kind.Value == type.Name).Select(r => r.Target) : [];
                    foreach (var next in stored.Concat(planned[at]))
                    {
                        pending.Push(next);
                    }
                }
            }

            if (closes)
            {
                violations.Add(Refuse($"Link '{type.Name}' from '{source}' to '{link.Target}' would close a cycle; the type forbids cycles.", link));
            }
            else if (truncated)
            {
                violations.Add(Refuse($"Link '{type.Name}' from '{source}' to '{link.Target}' cannot be checked for cycles: the walk passed {walkLimit} items.", link));
            }
        }

        return violations;
    }
}
