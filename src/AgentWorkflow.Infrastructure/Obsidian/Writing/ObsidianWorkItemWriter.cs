using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Writing;

// Legacy notes stay read-only until a migrating decorator converts them.
public sealed class ObsidianWorkItemWriter(ObsidianClient client, IOptionsMonitor<ObsidianReadingOptions> reading) : IWriter<WorkItemId, WorkItem>
{
    public Task<Outcome<ConcurrencyToken>> SaveAsync(WorkItem aggregate, ConcurrencyToken? expected, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        var creates = aggregate.PendingChanges.OfType<WorkItemChange.Created>().Any();
        if (creates != (expected is null))
        {
            return Task.FromResult(Fail(ViolationCode.Rejected, creates ? "A new item takes no expected token." : "An update needs the token its item was read with.", aggregate.Id));
        }

        if (aggregate.PendingChanges.Count == 0)
        {
            return Task.FromResult(Outcome.Ok(expected!));
        }

        return StoreTransport.GuardAsync(() => creates ? CreateAsync(aggregate, ct) : UpdateAsync(aggregate, expected!, ct));
    }

    private async Task<Outcome<ConcurrencyToken>> CreateAsync(WorkItem item, CancellationToken ct)
    {
        var rendered = NoteRenderer.Render(item);
        if (rendered is not Outcome<string>.Ok { Value: var markdown })
        {
            return Failed(rendered);
        }

        return await client.CreateNoteAsync(item.Id, markdown, ct) is Outcome<WorkItemId>.Failed refused
            ? Outcome.Fail<ConcurrencyToken>(refused.Violations)
            : await client.GetVersionAsync(item.Id, ct);
    }

    private async Task<Outcome<ConcurrencyToken>> UpdateAsync(WorkItem item, ConcurrencyToken expected, CancellationToken ct)
    {
        if (await client.GetNoteAsync(item.Id, ct) is not Outcome<string>.Ok { Value: var markdown })
        {
            return await IsLegacyAsync(LegacyNoteParser.ParentOf(item.Id), ct)
                ? Legacy(item.Id)
                : Fail(ViolationCode.NotFound, $"Note for '{item.Id}' not found.", item.Id);
        }

        var note = MarkdownNote.Parse(markdown, reading.CurrentValue);
        if (note.Problems.Count > 0)
        {
            return Fail(ViolationCode.MalformedNote, string.Join(" ", note.Problems), item.Id);
        }

        if (note.Get(NoteKeys.Type) is null)
        {
            return Legacy(item.Id);
        }

        var planned = NotePatchPlan.For(item, note);
        if (planned is not Outcome<IReadOnlyList<PatchInstruction>>.Ok { Value: var plan })
        {
            return Failed(planned);
        }

        var token = expected;
        foreach (var instruction in plan)
        {
            if (await client.PatchAsync(item.Id, instruction, token, ct) is Outcome<string>.Failed refused)
            {
                return Outcome.Fail<ConcurrencyToken>(refused.Violations);
            }

            // PATCH answers with the document, not its version (F-9), so the next token is re-read.
            // An edit landing between the PATCH and this GET is adopted unseen: the live check decides if that window stays.
            var version = await client.GetVersionAsync(item.Id, ct);
            if (version is not Outcome<ConcurrencyToken>.Ok { Value: var next })
            {
                return version;
            }

            token = next;
        }

        return Outcome.Ok(token);
    }

    private async Task<bool> IsLegacyAsync(WorkItemId? id, CancellationToken ct) =>
        id is not null
        && await client.GetNoteAsync(id, ct) is Outcome<string>.Ok { Value: var markdown }
        && MarkdownNote.Parse(markdown, reading.CurrentValue) is { Problems.Count: 0 } note
        && note.Get(NoteKeys.Type) is null;

    private static Outcome<ConcurrencyToken> Failed<T>(Outcome<T> outcome) =>
        Outcome.Fail<ConcurrencyToken>(((Outcome<T>.Failed)outcome).Violations);

    private static Outcome<ConcurrencyToken> Legacy(WorkItemId id) =>
        Fail(ViolationCode.LegacyFormat, "Legacy notes are read-only until migrated.", id);

    private static Outcome<ConcurrencyToken> Fail(ViolationCode code, string message, WorkItemId id) =>
        Outcome.Fail<ConcurrencyToken>(new Violation(code, message, id.Value));
}
