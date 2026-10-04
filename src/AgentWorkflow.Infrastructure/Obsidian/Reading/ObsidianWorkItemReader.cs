using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using AgentWorkflow.Infrastructure.Workflows;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Reads never write. Legacy notes are read as a parent plus embedded children sharing its token.
public sealed class ObsidianWorkItemReader(
    ObsidianClient client,
    IOptionsMonitor<ObsidianOptions> obsidian,
    IOptionsMonitor<ObsidianReadingOptions> reading,
    IOptionsMonitor<LegacyReadingOptions> legacy,
    ILinkNames linkNames) : IWorkItemReader
{
    // The composition root resolves this one: the link names come from the registered workflows.
    public ObsidianWorkItemReader(
        ObsidianClient client,
        IOptionsMonitor<ObsidianOptions> obsidian,
        IOptionsMonitor<ObsidianReadingOptions> reading,
        IOptionsMonitor<LegacyReadingOptions> legacy,
        YamlWorkflowDefinitionReader definitions,
        IOptions<WorkflowRegistryOptions> registry)
        : this(client, obsidian, reading, legacy, new RegisteredLinkNames(definitions, registry))
    {
    }

    public ProviderCapabilities Capabilities => ObsidianQueryCapabilities.For(reading.CurrentValue, linkNames.Names);

    public Task<Versioned<WorkItem>?> GetAsync(WorkItemId id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        return StoreTransport.GuardAsync(() => ReadItemAsync(id, ct));
    }

    public Task<Versioned<IReadOnlyDictionary<SectionName, string>>?> GetSectionsAsync(
        WorkItemId id, IReadOnlyCollection<SectionName> sections, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(sections);
        return StoreTransport.GuardAsync(() => ReadSectionsAsync(id, sections, ct));
    }

    // Unsupported specs fail before any request: callers are expected to have run Capabilities.Check.
    public async IAsyncEnumerable<Versioned<WorkItem>> QueryAsync(ISpecification<WorkItem> spec, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (new JsonLogicTranslator(Capabilities, obsidian.CurrentValue.NotesFolder).Translate(spec) is not Outcome<JsonNode>.Ok { Value: var query } )
        {
            throw new NotSupportedException(string.Join(" ", Capabilities.Check(spec).Select(v => v.Message).DefaultIfEmpty("Query is not supported by this store.")));
        }

        foreach (var item in await StoreTransport.GuardAsync(() => MatchingAsync(spec, query, ct)))
        {
            yield return item;
        }
    }

    private async Task<Versioned<WorkItem>?> ReadItemAsync(WorkItemId id, CancellationToken ct)
    {
        if (await ReadNoteAsync(id, ct) is not { } note)
        {
            return await EmbeddedAsync(id, ct);
        }

        var index = await ChildIndexAsync(ct);
        var item = Assembler().Assemble(id, note.Token, note.Markdown, index).Item;
        return item.Value.Parent is { } parent && LegacyNoteParser.CanEmbed(parent, id.Value) && await EmbeddedInAsync(parent, id, index, ct) is { } embedded
            ? embedded
            : item;
    }

    private async Task<Versioned<IReadOnlyDictionary<SectionName, string>>?> ReadSectionsAsync(
        WorkItemId id, IReadOnlyCollection<SectionName> sections, CancellationToken ct)
    {
        if (await ReadNoteAsync(id, ct) is { } note)
        {
            var all = MarkdownNote.Parse(note.Markdown, reading.CurrentValue).FirstSections();
            return new(Pick(sections, name => all.TryGetValue(name.Value, out var content) ? content : null), note.Token);
        }

        return await EmbeddedAsync(id, ct) is { } embedded
            ? new(Pick(sections, name => embedded.Value.Sections.GetValueOrDefault(name)), embedded.Token, embedded.Store)
            : null;
    }

    private async Task<List<Versioned<WorkItem>>> MatchingAsync(ISpecification<WorkItem> spec, JsonNode query, CancellationToken ct)
    {
        var folder = obsidian.CurrentValue.NotesFolder;
        var hits = await client.SearchAsync(query, ct);
        var legacyHits = await client.SearchAsync(JsonLogicTranslator.LegacyNotes.DeepClone(), ct);
        var index = await ChildIndexAsync(ct);
        var items = new Dictionary<WorkItemId, Versioned<WorkItem>>();
        var embeddedIds = new HashSet<WorkItemId>();
        foreach (var id in hits.Concat(legacyHits).Select(h => NotePaths.IdOf(h.Filename, folder)).OfType<WorkItemId>().Distinct())
        {
            if (await ReadNoteAsync(id, ct) is not { } note)
            {
                continue;
            }

            var family = Assembler().Assemble(id, note.Token, note.Markdown, index);
            if (!embeddedIds.Contains(id))
            {
                items[id] = family.Item;
            }

            foreach (var child in family.Embedded)
            {
                items[child.Value.Id] = child;
                embeddedIds.Add(child.Value.Id);
            }
        }

        return [.. items.Values.Where(i => spec.IsSatisfiedBy(i.Value))];
    }

    private NoteAssembler Assembler() => new(new LegacyNoteParser(legacy.CurrentValue), reading.CurrentValue, linkNames.Names);

    // Version first: an edit between the two GETs leaves the token older than the content, so a later write gets 412.
    private async Task<(ConcurrencyToken Token, string Markdown)?> ReadNoteAsync(WorkItemId id, CancellationToken ct) =>
        await client.GetVersionAsync(id, ct) is Outcome<ConcurrencyToken>.Ok { Value: var token }
        && await client.GetNoteAsync(id, ct) is Outcome<string>.Ok { Value: var markdown }
            ? (token, markdown)
            : null;

    private async Task<ChildIndex> ChildIndexAsync(CancellationToken ct)
    {
        var folder = obsidian.CurrentValue.NotesFolder;
        var hits = (await client.SearchAsync(JsonLogicTranslator.ParentLinks.DeepClone(), ct))
            .Select(h => (Child: NotePaths.IdOf(h.Filename, folder), Hit: h))
            .Where(h => h.Child is not null)
            .ToList();
        return new(hits.SelectMany(h => Links(h.Hit).Select(parent => (h.Child!, parent))));
    }

    // Too deep to read as a value: any wikilink string inside may be the parent, so all count (never under-match).
    private static IEnumerable<WorkItemId> Links(SearchHit hit) =>
        hit.IsReadable ? Links(hit.Result) : hit.Strings.Select(Wikilink.TryParse).OfType<WorkItemId>();

    // Every listed value counts: the mapper keeps extras as parent relations, so none may lose its child.
    private static IEnumerable<WorkItemId> Links(JsonElement parent) => parent.ValueKind switch
    {
        JsonValueKind.String => Wikilink.TryParse(parent.GetString()) is { } id ? [id] : [],
        JsonValueKind.Array => parent.EnumerateArray().SelectMany(Links),
        _ => [],
    };

    // No note of its own: the id may be a child still embedded in its legacy parent.
    private async Task<Versioned<WorkItem>?> EmbeddedAsync(WorkItemId id, CancellationToken ct) =>
        LegacyNoteParser.ParentOf(id) is { } parent ? await EmbeddedInAsync(parent, id, ChildIndex.Empty, ct) : null;

    // Embedded entry wins over the child's own note until migration commits.
    private async Task<Versioned<WorkItem>?> EmbeddedInAsync(WorkItemId parent, WorkItemId id, ChildIndex index, CancellationToken ct) =>
        await ReadNoteAsync(parent, ct) is { } note
            ? Assembler().Assemble(parent, note.Token, note.Markdown, index).Embedded.FirstOrDefault(c => c.Value.Id == id)
            : null;

    private static IReadOnlyDictionary<SectionName, string> Pick(IEnumerable<SectionName> names, Func<SectionName, string?> find) =>
        names.Distinct().Select(n => (Name: n, Content: find(n))).Where(s => s.Content is not null).ToDictionary(s => s.Name, s => s.Content!);
}
