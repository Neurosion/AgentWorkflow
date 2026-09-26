using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using K = AgentWorkflow.Infrastructure.Obsidian.Reading.NoteKeys;

namespace AgentWorkflow.Infrastructure.Obsidian.Writing;

// Whole typed note for a create. Each frontmatter value is JSON, which is YAML: quoting and escaping come for free,
// so no text can end the frontmatter or start a key.
internal static partial class NoteRenderer
{
    public const int SectionLevel = 2;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]*$")]
    private static partial Regex PlainKey();

    public static Outcome<string> Render(WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var relations = item.Relations.Where(r => NoteLayout.IsStored(r.Kind)).ToList();
        if (NoteLayout.Check(item.Sections.Keys, relations.Select(r => r.Kind)) is { Count: > 0 } rejected)
        {
            return Outcome.Fail<string>(rejected);
        }

        var fields = new List<(string Key, JsonNode? Value)>
        {
            (K.Type, item.Type.Value),
            (K.Parent, item.Parent is { } parent ? NoteValues.Link(parent) : null),
            (K.Status, item.State.Value),
            (K.Title, item.Title),
            (K.Lease, NoteValues.Lease(item.Lease)),
            (K.Priority, item.Priority),
            (K.Assignee, item.Assignee?.Value),
            (K.Scope, item.Scope.IsEmpty ? null : NoteValues.Scope(item.Scope)),
            (K.Origin, NoteValues.Origin(item.Origin)),
        };
        fields.AddRange(relations.GroupBy(r => r.Kind).Select(g => (g.Key.Value, (JsonNode?)NoteValues.Links(g.Select(r => r.Target)))));
        fields.Add((K.Activities, item.Activities.Count == 0 ? null : NoteValues.Activities(item.Activities)));
        fields.Add((K.Transitions, item.Transitions.Count == 0 ? null : NoteValues.Transitions(item.Transitions)));
        fields.Add((K.Decisions, item.Decisions.Count == 0 ? null : NoteValues.Decisions(item.Decisions)));
        fields.Add((K.Tags, item.Tags.Count == 0 ? null : NoteValues.Strings(item.Tags)));

        var note = new StringBuilder("---\n");
        foreach (var (key, value) in fields.Where(f => f.Value is not null))
        {
            note.Append(PlainKey().IsMatch(key) ? key : JsonValue.Create(key).ToJsonString(Json)).Append(": ").Append(value!.ToJsonString(Json)).Append('\n');
        }

        // The H1 gives later heading PATCHes a stable parent to target sections under.
        note.Append("---\n# ").Append(item.Id.Value).Append('\n');
        foreach (var (name, content) in item.Sections)
        {
            note.Append("\n## ").Append(name.Value).Append("\n\n").Append(SectionText.Escape(content, SectionLevel)).Append('\n');
        }

        return Outcome.Ok(note.ToString());
    }
}
