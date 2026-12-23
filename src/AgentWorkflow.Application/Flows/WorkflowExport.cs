using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Application.Flows;

// The loaded workflow as a document for readers outside the engine (viewers, docs): every type, state, move, part and role in
// definition order, after template and `shared` expansion, as the engine runs it. Format reference: docs/workflow-export.md.
public static class WorkflowExport
{
    public const string Format = "agentworkflow.workflow-export";
    public const int Version = 2;

    private const string System = "system";
    private const string EffectHandler = "effect";
    private const string FileChildren = "file-children";

    // fallbackId names the workflow when the file has no `id:`. source is the definition file: its name (no path) and text, LF line ends.
    public static WorkflowExportDocument Of(CombinedDefinition definition, string fallbackId, ExportSource source)
    {
        var parts = definition.Parts ?? PartSet.Empty;
        var reads = definition.Reads!;
        var creates = CreateOffer.Of(definition.Actions, definition.Initials);
        var types = reads.Stages.Keys.Select(t => TypeOf(definition, reads, parts, creates, t)).ToList();
        var offered = types.Where(t => t.Create is not null).ToList();
        var result = new WorkflowExportDocument(
            Format, Version, new ExportWorkflow(definition.Id ?? fallbackId), Roles(definition, reads), [.. parts.Parts.Values.Select(PartOf)], types,
            source.File, source.Text, WorkflowGlossary.Terms, [.. offered.Select(t => t.Name)], [.. offered.Select(t => new ExportCreators(t.Name, t.Create!.Roles))]);
        return result;
    }

    private static IReadOnlyList<string> Roles(CombinedDefinition definition, DefinitionReads reads) =>
        [.. (reads.Access?.Declared ?? []).Concat(definition.Actions.SelectMany(a => a.Roles)).Where(r => r != System).Distinct().Order(StringComparer.Ordinal)];

    private static ExportPart PartOf(PartDefinition part) =>
        new(part.Name, Text(part.Title), Text(part.Schema.GetValueOrDefault("description") as string), part.Schema);

    private static ExportType TypeOf(CombinedDefinition definition, DefinitionReads reads, PartSet parts, IReadOnlyList<CreateOffer> creates, string type)
    {
        var create = creates.FirstOrDefault(c => c.Type == type);
        var terminal = definition.Terminal?.GetValueOrDefault(type) ?? [];
        var refinements = parts.Parts.Values
            .Select(p => (Part: p.Name, Schema: parts.Refinement(type, p.Name))).Where(r => r.Schema is { Count: > 0 })
            .Select(r => new ExportRefinement(r.Part, r.Schema!)).ToList();
        var states = reads.Stages[type].Keys.Select(s => new ExportState(s, terminal.Contains(s), Moves(definition, reads, type, s), Described(definition, new(type, s)))).ToList();
        var result = new ExportType(
            type,
            definition.RootIds?.GetValueOrDefault(type)?.Prefix,
            definition.Initials.GetValueOrDefault(type, ""),
            reads.FileScopeTypes.Contains(type),
            create is null ? null : new ExportCreate(create.Roles, OutputOf(create.Requires, [])),
            refinements.Count == 0 ? null : refinements,
            states,
            Described(definition, new(type)));
        return result;
    }

    private static string? Described(CombinedDefinition definition, DescriptionKey key) => definition.Descriptions.GetValueOrDefault(key);

    private static IReadOnlyList<ExportMove> Moves(CombinedDefinition definition, DefinitionReads reads, string type, string state) =>
        [.. definition.Actions.Where(a => (a.Type is null || a.Type == type) && a.From == state).Select(a => MoveOf(definition, reads, type, a))];

    private static ExportMove MoveOf(CombinedDefinition definition, DefinitionReads reads, string type, ActionDefinition action) =>
        new(
            ActionFacts.Trigger(action),
            action.On.Data?.ContainsKey("trigger") == true ? null : action.On.Name,
            ActionFacts.Target(action),
            action.Do?.Any(c => c.Name == LogNames.Return) == true ? true : null,
            action.Roles,
            ActionFacts.Claims(action) ? ClaimOf(reads, type, action) : null,
            Calls(action.If),
            Calls(action.Before),
            Calls(action.Do),
            Calls(action.After),
            OutputOf(Requirements.Of(action), Files(action)),
            action.On.Name == EffectHandler ? null : Described(definition, new(type, action.From, action.Name)));

    // Stage context only where the move takes a lease: the holder reads those parts there.
    private static ExportClaim ClaimOf(DefinitionReads reads, string type, ActionDefinition action)
    {
        var stage = reads.Stages[type].GetValueOrDefault(action.From);
        var contexts = action.Roles.Select(r => (Role: r, Context: stage?.For(r))).Where(c => c.Context is not null)
            .Select(c => new ExportRead(c.Role, Names(c.Context!.Parts), Names(c.Context.Parent))).ToList();
        return new ExportClaim(ActionFacts.LeaseDuration(action), contexts.Count == 0 ? null : contexts);
    }

    private static IReadOnlyList<string>? Names(IReadOnlyList<string> names) => names.Count == 0 ? null : names;

    private static IReadOnlyList<ExportCall>? Calls(IReadOnlyList<CommandCall>? calls) =>
        calls is { Count: > 0 } ? [.. calls.Select(c => new ExportCall(c.Name, c.Inputs is { Count: > 0 } ? c.Inputs : null))] : null;

    private static IReadOnlyList<string> Files(ActionDefinition action) =>
        [.. (action.Do ?? []).Where(c => c.Name == FileChildren).SelectMany(c => c.Inputs?.GetValueOrDefault("types") switch
        {
            string text => text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            global::System.Collections.IEnumerable many => many.Cast<object?>().OfType<string>(),
            _ => [],
        }).Distinct()];

    private static ExportOutput? OutputOf(MoveRequires? needs, IReadOnlyList<string> files)
    {
        var binds = needs?.Binds.Select(b => new ExportBind(b.Property, b.Part, b.Mode)).ToList() ?? [];
        var fields = needs?.Fields ?? [];
        if (needs?.Schema is not { Count: > 0 } && fields.Count == 0 && binds.Count == 0 && files.Count == 0) return null;
        return new ExportOutput(
            needs?.Schema is { Count: > 0 } schema ? schema : null,
            fields.Count == 0 ? null : fields,
            binds.Count == 0 ? null : binds,
            files.Count == 0 ? null : files);
    }

    private static string? Text(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

public sealed record WorkflowExportDocument(
    string Format, int FormatVersion, ExportWorkflow Workflow, IReadOnlyList<string> Roles, IReadOnlyList<ExportPart> Parts, IReadOnlyList<ExportType> Types,
    string SourceFile, string Source, IReadOnlyList<ExportTerm> Glossary, IReadOnlyList<string> TopTypes, IReadOnlyList<ExportCreators> Creators);

// The definition file as read: File is the name without any directory, Text has LF line ends and no byte order mark.
public sealed record ExportSource(string File, string Text);

public sealed record ExportTerm(string Term, string Text);

public sealed record ExportCreators(string Type, IReadOnlyList<string> Roles);

public sealed record ExportWorkflow(string Id);

public sealed record ExportPart(string Name, string? Title, string? Description, IReadOnlyDictionary<string, object?> Schema);

public sealed record ExportType(
    string Name, string? IdPrefix, string Initial, bool FileScope, ExportCreate? Create, IReadOnlyList<ExportRefinement>? PartRefinements, IReadOnlyList<ExportState> States, string? Description = null);

public sealed record ExportRefinement(string Part, IReadOnlyDictionary<string, object?> Schema);

public sealed record ExportCreate(IReadOnlyList<string> Roles, ExportOutput? Output);

public sealed record ExportState(string Name, bool Terminal, IReadOnlyList<ExportMove> Moves, string? Description = null);

public sealed record ExportMove(
    string Trigger, string? On, string? To, bool? Returns, IReadOnlyList<string> Roles, ExportClaim? Claim,
    IReadOnlyList<ExportCall>? Guards, IReadOnlyList<ExportCall>? Before, IReadOnlyList<ExportCall>? Do, IReadOnlyList<ExportCall>? After, ExportOutput? Output, string? Description = null);

public sealed record ExportClaim(string? Lease, IReadOnlyList<ExportRead>? Reads);

public sealed record ExportRead(string Role, IReadOnlyList<string>? Parts, IReadOnlyList<string>? ParentParts);

public sealed record ExportCall(string Name, IReadOnlyDictionary<string, object?>? Inputs);

public sealed record ExportOutput(
    IReadOnlyDictionary<string, object?>? Schema, IReadOnlyList<string>? Fields, IReadOnlyList<ExportBind>? Binds, IReadOnlyList<string>? Files);

public sealed record ExportBind(string Property, string Part, string Mode);
