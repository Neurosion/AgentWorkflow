using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Workflows;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// The store is shared by every workflow, so it reads the union of all registered catalogs. Re-read when a definition file changes.
public sealed class RegisteredLinkNames(YamlWorkflowDefinitionReader definitions, IOptions<WorkflowRegistryOptions> registry) : ILinkNames
{
    private readonly object _gate = new();
    private (string Stamp, IReadOnlySet<string> Names)? _cached;

    public IReadOnlySet<string> Names
    {
        get
        {
            var paths = registry.Value.Workflows.Values.Select(w => w.Path).Where(p => p.Length > 0).Order(StringComparer.Ordinal).ToList();
            var stamp = string.Join('|', paths.Select(p => $"{p}@{Stamp(p)}"));
            lock (_gate)
            {
                if (_cached is not { } cached || cached.Stamp != stamp)
                {
                    _cached = cached = (stamp, Load(paths));
                }

                return cached.Names;
            }
        }
    }

    private static long Stamp(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : -1;

    // An unreadable or invalid definition fails its own calls loudly; it adds no names here.
    private HashSet<string> Load(IEnumerable<string> paths) =>
        [.. paths.SelectMany(p => definitions.Read(p) is Outcome<LoadedWorkflow>.Ok { Value: var loaded } ? loaded.Definition.Links.Select(l => l.Name) : [])];
}
