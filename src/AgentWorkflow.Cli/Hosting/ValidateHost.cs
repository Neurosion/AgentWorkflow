using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application.Flows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Cli.Hosting;

// Stores stays behind the composition root (see CompositionRootTests); Cli/ValidateWorkflowCommand only sees an IHost.
public static class ValidateHost
{
    // --repo-root / Worktree__RepoRoot decide whether {repo}/{worktree} commands are available, exactly as on the server.
    // Deliberately not AddAgentWorkflowServer: validating a definition needs no store, token key or registry.
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = HostBuilders.Create(args);
        builder.Logging.ClearProviders();
        return builder;
    }

    // One line per violation: "<code> <yaml path>: <message>". No errors = valid; warnings never fail it. The configured store's
    // layout warnings (Store:Kind) join the definition's.
    public static (IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings) Validate(IHost host, string path)
    {
        var loaded = Read(host, path).Definition;
        if (!loaded.IsOk) return ([Line(loaded.Violation!)], []);
        var layout = StoreModules.LayoutWarnings(host.Services.GetRequiredService<IConfiguration>(), PartLayout.Of(loaded.Value!.Parts ?? PartSet.Empty));
        if (!layout.IsOk) return ([Line(layout.Violation!)], []);
        return ([], [.. (loaded.Value!.Warnings ?? []).Concat(layout.Value!).Select(w => "warning " + Line(w))]);
    }

    // One Mermaid block per item type (or the one named), from the same load the server does. Errors as in Validate.
    public static (IReadOnlyList<string> Errors, IReadOnlyList<(string Type, string Mermaid)> Diagrams) Diagrams(IHost host, string path, string? type, DiagramDetail detail, bool grouped)
    {
        var loaded = Read(host, path).Definition;
        if (!loaded.IsOk)
        {
            return ([Line(loaded.Violation!)], []);
        }

        var def = loaded.Value!;
        var diagram = new EngineDiagram(def.Actions, def.Initials, def.Terminal ?? new Dictionary<string, IReadOnlyList<string>>(), def.Reads!);
        var types = diagram.Types.Where(t => type is null || t == type).ToList();
        return types.Count == 0
            ? ([$"unknown-type: no type '{type}'. Types: {string.Join(", ", diagram.Types)}."], [])
            : grouped
                ? ([], [("workflow", diagram.RenderGrouped(detail, type))])
                : ([], [.. types.Select(t => (t, diagram.Render(t, detail)))]);
    }

    // The JSON export of the loaded definition (null Json on error) plus the lint warnings as "warning <code> <yaml path>: <message>".
    // ReadAllText drops a UTF-8 byte order mark; the source goes out with LF line ends so goldens match on every OS.
    // The fallback workflow id is the file name up to its first dot, as the server names an unnamed workflow.
    public static (IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, string? Json) Export(IHost host, string path)
    {
        var (loaded, stepDescriptions) = Read(host, path);
        if (!loaded.IsOk)
        {
            return ([Line(loaded.Violation!)], [], null);
        }

        var def = loaded.Value!;
        var name = Path.GetFileName(path);
        var text = File.ReadAllText(path).ReplaceLineEndings("\n");
        var json = WorkflowExportJson.Serialize(WorkflowExport.Of(def, name.Split('.')[0], new ExportSource(name, text), stepDescriptions));
        return ([], [.. (def.Warnings ?? []).Select(w => "warning " + Line(w))], json);
    }

    private static (Outcome<CombinedDefinition> Definition, IReadOnlyDictionary<string, string>? StepDescriptions) Read(IHost host, string path)
    {
        var config = host.Services.GetRequiredService<IConfiguration>();
        var catalog = EngineComposition.Catalog(config, config["commands"], config["repo-root"]);
        return (EngineWorld.Load(path, null, catalog), catalog?.Descriptions);
    }

    private static string Line(Violation v) => v.Target is null ? $"{v.Code}: {v.Message}" : $"{v.Code} {v.Target}: {v.Message}";
}
