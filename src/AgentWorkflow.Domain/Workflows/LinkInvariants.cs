using AgentWorkflow.Domain.Primitives;
using static AgentWorkflow.Domain.Workflows.Invalid;

namespace AgentWorkflow.Domain.Workflows;

// The catalog itself: complete entries, unique names, inverses that collide with nothing, declared types.
internal sealed class LinkInvariants(DefinitionScope scope, IReadOnlyList<LinkTypeDefinition> links)
{
    public IEnumerable<Violation> Check() =>
    [
        .. links.SelectMany(Entry),
        .. links.Where(l => !string.IsNullOrWhiteSpace(l.Name)).GroupBy(l => l.Name).Where(g => g.Count() > 1)
            .Select(g => Rejected($"Link '{g.Key}' is declared more than once.", g.Key)),
        .. links.SelectMany(Clash),
    ];

    private IEnumerable<Violation> Entry(LinkTypeDefinition link)
    {
        var what = $"Link '{(string.IsNullOrWhiteSpace(link.Name) ? "(unnamed)" : link.Name)}'";
        return
        [
            .. If(string.IsNullOrWhiteSpace(link.Name), () => Rejected($"{what} is missing 'name'.", "name")),
            .. If(link.Sources.Count == 0, () => Rejected($"{what} is missing 'sources'.", "sources")),
            .. If(link.Targets.Count == 0, () => Rejected($"{what} is missing 'targets'.", "targets")),
            .. If(!Enum.IsDefined(link.Cardinality), () => Rejected($"{what} is missing 'cardinality'.", "cardinality")),
            .. If(string.IsNullOrWhiteSpace(link.Inverse), () => Rejected($"{what} is missing 'inverse'.", "inverse")),
            .. link.Sources.SelectMany(t => scope.Declared(t, $"{what} source")),
            .. link.Targets.SelectMany(t => scope.Declared(t, $"{what} target")),
        ];
    }

    // Reported once per clash: against a name on the inverse's owner, against an inverse on the later link.
    private IEnumerable<Violation> Clash(LinkTypeDefinition link, int index)
    {
        if (string.IsNullOrWhiteSpace(link.Inverse))
        {
            yield break;
        }

        if (link.Inverse == link.Name)
        {
            yield return Rejected($"Link '{link.Name}' has an inverse equal to its own name.", link.Inverse);
        }
        else if (links.Any(o => o != link && o.Name == link.Inverse)
                 || links.Take(index).Any(o => o.Inverse == link.Inverse))
        {
            yield return Rejected($"Link '{link.Name}' has inverse '{link.Inverse}', which another link already uses as its name or inverse.", link.Inverse);
        }
    }
}
