using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Options;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Infrastructure.Obsidian.Ids;

// Counter = parent frontmatter `next-child: {<suffix>: <next n>}`, written whole by one token-checked PATCH.
// Existing children still bound the start, so a stale, missing or hand-broken counter can't hand out a used id.
public sealed class ObsidianChildIdAllocator(
    ObsidianClient client, IWorkItemReader reader, IOptionsMonitor<ObsidianReadingOptions> reading) : IChildIdAllocator
{
    public Task<Outcome<ChildIdBlock>> ReserveAsync(
        WorkItemId parent, IReadOnlyDictionary<string, int> countBySuffix, ConcurrencyToken? expected, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(countBySuffix);
        if (countBySuffix.Count == 0)
        {
            throw new ArgumentException("At least one suffix is needed.", nameof(countBySuffix));
        }

        foreach (var (suffix, count) in countBySuffix)
        {
            if (suffix.Length == 0 || !suffix.All(char.IsAsciiLetter) || count < 1)
            {
                throw new ArgumentException($"Suffix '{suffix}' must be ASCII letters with a count of at least 1.", nameof(countBySuffix));
            }
        }

        return StoreTransport.GuardAsync(() => ReserveCoreAsync(parent, countBySuffix, expected, ct));
    }

    private async Task<Outcome<ChildIdBlock>> ReserveCoreAsync(
        WorkItemId parent, IReadOnlyDictionary<string, int> countBySuffix, ConcurrencyToken? expected, CancellationToken ct)
    {
        if (await reader.GetAsync(parent, ct) is not { } read)
        {
            return Fail(ViolationCode.NotFound, $"No item '{parent}' to reserve child ids on.", parent);
        }

        // Legacy children are embedded without notes; numbering them needs the family migrated first (decorator).
        if (read.Store.Warnings.Any(w => w.Code == ViolationCode.LegacyFormat))
        {
            return Fail(ViolationCode.LegacyFormat, $"'{parent}' is in the legacy layout; child ids can't be reserved on it.", parent);
        }

        // Read after the token, so a change in between makes the PATCH 412 rather than reserve from stale content.
        var note = await client.GetNoteAsync(parent, ct);
        if (note is not Outcome<string>.Ok { Value: var markdown })
        {
            return Outcome.Fail<ChildIdBlock>(((Outcome<string>.Failed)note).Violations);
        }

        var counter = MarkdownNote.Parse(markdown, reading.CurrentValue).Get(NoteKeys.NextChild) as YamlMappingNode;
        var existing = read.Value.Relations.Where(r => r.Kind == RelationKind.Child).Select(r => r.Target).ToList();
        if (Reserve(counter, countBySuffix, existing) is not var (first, next))
        {
            return Fail(ViolationCode.Rejected, $"Child numbering on '{parent}' would pass {int.MaxValue}.", parent);
        }

        var patch = PatchInstruction.Frontmatter(NoteKeys.NextChild, PatchOperation.Replace, next, createTargetIfMissing: true);
        if (await client.PatchAsync(parent, patch, expected ?? read.Token, ct) is Outcome<string>.Failed failed)
        {
            return Outcome.Fail<ChildIdBlock>(failed.Violations);
        }

        // F-9: unverified whether the PATCH response carries the new version, so it is re-read.
        var version = await client.GetVersionAsync(parent, ct);
        return version is Outcome<ConcurrencyToken>.Ok { Value: var token }
            ? Outcome.Ok(new ChildIdBlock(first, token))
            : Outcome.Fail<ChildIdBlock>(((Outcome<ConcurrencyToken>.Failed)version).Violations);
    }

    private static (IReadOnlyDictionary<string, int> First, JsonObject Next)? Reserve(
        YamlMappingNode? counter, IReadOnlyDictionary<string, int> countBySuffix, IReadOnlyList<WorkItemId> existing)
    {
        var next = Carried(counter);
        var first = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (suffix, count) in countBySuffix)
        {
            int start;
            try
            {
                start = ChildIds.Start(suffix, counter?.Get(suffix).Integer() is > 0 and var n ? n : null, existing);
            }
            catch (OverflowException)
            {
                return null;
            }

            if ((long)start + count > int.MaxValue)
            {
                return null;
            }

            first[suffix] = start;
            next[suffix] = start + count;
        }

        return (first, next);
    }

    // The PATCH replaces the whole object, so other suffixes' values are written back as read.
    private static JsonObject Carried(YamlMappingNode? counter)
    {
        var carried = new JsonObject();
        foreach (var (key, value) in counter?.Children ?? Enumerable.Empty<KeyValuePair<YamlNode, YamlNode>>())
        {
            if (key.Text() is { } suffix && value.Text() is { } text)
            {
                carried[suffix] = value.Integer() is { } n ? JsonValue.Create(n) : JsonValue.Create(text);
            }
        }

        return carried;
    }

    private static Outcome<ChildIdBlock> Fail(ViolationCode code, string message, WorkItemId parent) =>
        Outcome.Fail<ChildIdBlock>(new Violation(code, message, parent.Value));
}
