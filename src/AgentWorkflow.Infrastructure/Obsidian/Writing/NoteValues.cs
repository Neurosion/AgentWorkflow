using System.Globalization;
using System.Text.Json.Nodes;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using K = AgentWorkflow.Infrastructure.Obsidian.Reading.NoteKeys;

namespace AgentWorkflow.Infrastructure.Obsidian.Writing;

// Frontmatter values in the shape WorkItemNoteMapper reads; shared by create rendering and PATCH so both agree.
internal static class NoteValues
{
    public static JsonNode? Lease(Lease? lease) =>
        lease is null ? null : new JsonObject { [K.Owner] = lease.Owner.Value, [K.Expires] = Time(lease.Expires) };

    public static JsonNode Scope(FileScope scope) => Strings(scope.Globs);

    public static JsonNode? Origin(Origin? origin) =>
        origin is null ? null : new JsonObject { [K.Op] = origin.Op.Value, [K.Stage] = origin.Stage.Value };

    public static JsonNode Link(WorkItemId id) => JsonValue.Create(Wikilink.Format(id));

    public static JsonNode Links(IEnumerable<WorkItemId> ids) => new JsonArray([.. ids.Select(Link)]);

    public static JsonNode Strings(IEnumerable<string> values) => new JsonArray([.. values.Select(v => (JsonNode)JsonValue.Create(v))]);

    public static JsonNode Activities(IEnumerable<Activity> activities) => new JsonArray([.. activities.Select(a => Entry(
        (K.Kind, a.Kind.Value),
        (K.Outcome, a.Outcome.Value),
        (K.Note, a.Note),
        (K.Actor, a.Actor.Value),
        (K.At, Time(a.At)),
        (K.Ref, a.Ref?.Value),
        (K.ResolvedAt, a.ResolvedAt is { } resolved ? Time(resolved) : null),
        (K.Findings, a.Findings.Count == 0 ? null : new JsonArray([.. a.Findings.Select(f => Entry((K.Title, f.Title), (K.Text, f.Text)))]))))]);

    public static JsonNode Transitions(IEnumerable<TransitionRecord> transitions) => new JsonArray([.. transitions.Select(t => Entry(
        (K.From, t.From.Value),
        (K.To, t.To.Value),
        (K.Role, t.Role.Value),
        (K.Actor, t.Actor.Value),
        (K.At, Time(t.At)),
        (K.Op, t.Op?.Value),
        (K.Cause, t.Cause?.Value)))]);

    public static JsonNode Decisions(IEnumerable<Decision> decisions) => new JsonArray([.. decisions.Select(d => Entry(
        (K.Question, d.Question),
        (K.Options, Strings(d.Options)),
        (K.AskedBy, d.AskedBy.Value),
        (K.AskedAt, Time(d.AskedAt)),
        (K.Answer, d.Answer),
        (K.AnsweredBy, d.AnsweredBy?.Value),
        (K.AnsweredAt, d.AnsweredAt is { } answered ? Time(answered) : null)))]);

    // UTC with only the fraction it needs: reads back to an equal DateTimeOffset.
    private static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", CultureInfo.InvariantCulture);

    // Absent values are left out: the mapper reads a missing key and a null one alike.
    private static JsonObject Entry(params (string Key, JsonNode? Value)[] fields) =>
        new(fields.Where(f => f.Value is not null).Select(f => KeyValuePair.Create(f.Key, f.Value)));
}
