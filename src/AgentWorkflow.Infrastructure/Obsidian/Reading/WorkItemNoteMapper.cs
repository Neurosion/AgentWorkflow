using AgentWorkflow.Domain.Primitives;
using System.Globalization;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using K = AgentWorkflow.Infrastructure.Obsidian.Reading.NoteKeys;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

// Typed note layout → WorkItem. Unreadable values become store violations (reconcile shows them), never exceptions.
// Keys the layout doesn't read (next-child, migration, create nonce, foreign keys) are ignored.
public static class WorkItemNoteMapper
{
    // WorkItem needs a title and state; these stand in when the note has none, alongside a blocking malformed-note.
    public static readonly StateName MissingState = new("missing-status");

    public static WorkItem Map(
        WorkItemId id, ItemTypeName type, MarkdownNote note, IEnumerable<WorkItemId> children, IReadOnlySet<RelationKind> relations, StoreFindings findings)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(note);
        ArgumentNullException.ThrowIfNull(relations);
        ArgumentNullException.ThrowIfNull(findings);
        var read = new NoteReading(id, note, relations, findings);
        foreach (var problem in note.Problems)
        {
            read.Malformed(problem);
        }

        var (parent, extraParents) = read.Parent();
        var stored = read.StoredRelations();
        stored.AddRange(extraParents.Select(p => new Relation(RelationKind.Parent, p)));
        var childIds = children.Distinct().Where(c => c != id).ToList();
        var typed = stored.Select(r => r.Target).Concat(childIds).Append(parent).OfType<WorkItemId>().ToHashSet();
        var references = References(note.Body).Where(r => r != id && !typed.Contains(r)).Distinct();
        return new WorkItem(
            id,
            type,
            read.Title(),
            read.State(),
            parent,
            read.Origin(),
            read.Scope(),
            read.Lease(out var malformedLease),
            malformedLease,
            read.Tags(),
            [.. stored, .. childIds.Select(c => new Relation(RelationKind.Child, c)), .. references.Select(r => new Relation(RelationKind.References, r))],
            note.FirstSections().Select(s => KeyValuePair.Create(new SectionName(s.Key), s.Value)),
            read.Activities(),
            read.Transitions(),
            note.Get(K.Priority).Integer(),
            note.Get(K.Assignee).NonBlank() is { } assignee ? new RoleName(assignee) : null,
            CustomFields(note, relations));
    }

    // Any other scalar frontmatter key is a candidate custom field: the workflow definition, not the store, says which
    // are declared, and a plain `5` or `true` reads as a number or flag while a quoted one stays text.
    private static IEnumerable<KeyValuePair<string, FieldValue>> CustomFields(MarkdownNote note, IReadOnlySet<RelationKind> relations)
    {
        foreach (var (key, value) in note.Frontmatter.Children)
        {
            if (key is YamlScalarNode { Value: { } name }
                && FieldDefinition.IsValidName(name)
                && !K.Reserved.Contains(name)
                && !FieldDefinition.Reserved.Contains(name)
                && !relations.Any(r => r.Value == name)
                && value is YamlScalarNode scalar
                && !scalar.IsNull())
            {
                yield return KeyValuePair.Create(name, Typed(scalar));
            }
        }
    }

    private static FieldValue Typed(YamlScalarNode scalar)
    {
        var text = scalar.Value!;
        if (scalar.Style is ScalarStyle.Plain or ScalarStyle.Any)
        {
            if (text is "true" or "false")
            {
                return new(FieldType.Flag, text);
            }

            if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                return new(FieldType.Number, number.ToString(CultureInfo.InvariantCulture));
            }
        }

        return new(FieldType.Text, text);
    }

    private static IEnumerable<WorkItemId> References(string body) =>
        Wikilink.FindAll(CodeFence.WithoutCode(body)).Select(Wikilink.TryParse).OfType<WorkItemId>();

    private sealed class NoteReading(WorkItemId id, MarkdownNote note, IReadOnlySet<RelationKind> readable, StoreFindings findings)
    {
        public void Malformed(string message) => findings.Block(ViolationCode.MalformedNote, message, id.Value);

        public string Title()
        {
            if (note.Get(K.Title).NonBlank() is { } title)
            {
                return title;
            }

            Malformed($"'{K.Title}' is missing or not text.");
            return id.Value;
        }

        public StateName State()
        {
            if (note.Get(K.Status).NonBlank() is { } status)
            {
                return new StateName(status);
            }

            Malformed($"'{K.Status}' is missing or not text.");
            return MissingState;
        }

        // Several links: the rest ride along as parent relations so reconcile reports illegal-child with every value.
        // Any other shape can't name a parent at all, so none is guessed.
        public (WorkItemId? Parent, IReadOnlyList<WorkItemId> Extra) Parent()
        {
            var node = note.Get(K.Parent);
            if (node.IsNull())
            {
                return (null, []);
            }

            if (Wikilink.TryParse(node.Text()) is { } parent)
            {
                return (parent, []);
            }

            if (node is YamlSequenceNode { Children.Count: > 1 } seq && seq.Select(n => Wikilink.TryParse(n.Text())).AllOrNull() is [var first, .. var rest])
            {
                return (first, rest);
            }

            findings.Block(ViolationCode.IllegalChild, $"'{K.Parent}' must be one \"[[id]]\" link, found '{node.Raw()}'.", id.Value);
            return (null, []);
        }

        public Lease? Lease(out string? malformed)
        {
            malformed = null;
            var node = note.Get(K.Lease);
            if (node.IsNull())
            {
                return null;
            }

            if (node is YamlMappingNode map
                && map.Get(K.Owner).NonBlank() is { } owner
                && map.Get(K.Expires).Timestamp() is { } expires)
            {
                return new Lease(new ActorId(owner), expires);
            }

            malformed = node.Raw();
            return null;
        }

        public Origin? Origin()
        {
            var node = note.Get(K.Origin);
            if (node.IsNull())
            {
                return null;
            }

            if (node is YamlMappingNode map && map.Get(K.Op).NonBlank() is { } op && map.Get(K.Stage).NonBlank() is { } stage)
            {
                return new Origin(new OperationId(op), new StateName(stage));
            }

            Malformed($"'{K.Origin}' needs '{K.Op}' and '{K.Stage}'.");
            return null;
        }

        public FileScope Scope()
        {
            var node = note.Get(K.Scope);
            if (node.IsNull())
            {
                return FileScope.Empty;
            }

            if (Strings(node) is { } globs && FileScope.Create(globs) is Outcome<FileScope>.Ok { Value: var scope })
            {
                return scope;
            }

            Malformed($"'{K.Scope}' must be a list of repo-relative globs.");
            return FileScope.Empty;
        }

        public IReadOnlyList<string> Tags()
        {
            var node = note.Get(K.Tags);
            if (node.IsNull())
            {
                return [];
            }

            if (node.NonBlank() is { } single)
            {
                return [single];
            }

            if (Strings(node) is { } tags)
            {
                return tags;
            }

            Malformed($"'{K.Tags}' must be text or a list of text.");
            return [];
        }

        public List<Relation> StoredRelations()
        {
            var relations = new List<Relation>();
            foreach (var (keyNode, value) in note.Frontmatter.Children)
            {
                if (keyNode is not YamlScalarNode { Value: { } key }
                    || RelationKind.Create(key) is not Outcome<RelationKind>.Ok { Value: var kind } || !readable.Contains(kind))
                {
                    continue;
                }

                if (Links(value) is { } links)
                {
                    relations.AddRange(links.Distinct().Select(t => new Relation(kind, t)));
                }
                else
                {
                    Malformed($"'{key}' must be \"[[id]]\" links, found '{value.Raw()}'.");
                }
            }

            return relations;
        }

        public List<Activity> Activities() => Entries(K.Activities, e =>
        {
            if (e.Get(K.Kind).NonBlank() is not { } kind || e.Get(K.Outcome).NonBlank() is not { } outcome
                || e.Get(K.Actor).NonBlank() is not { } actor || e.Get(K.At).Timestamp() is not { } at)
            {
                return null;
            }

            var resolvedNode = e.Get(K.ResolvedAt);
            var resolved = resolvedNode.Timestamp();
            if (!resolvedNode.IsNull() && resolved is null)
            {
                return null;
            }

            var findingsNode = e.Get(K.Findings);
            List<FindingRecord> records = [];
            if (!findingsNode.IsNull())
            {
                if (findingsNode is not YamlSequenceNode seq)
                {
                    return null;
                }

                foreach (var f in seq)
                {
                    if (f is not YamlMappingNode fm || fm.Get(K.Title).NonBlank() is not { } title || fm.Get(K.Text).NonBlank() is not { } text)
                    {
                        return null;
                    }

                    records.Add(new FindingRecord(title, text));
                }
            }

            return new Activity(new ActivityKind(kind), new ActivityOutcome(outcome), e.Get(K.Note).Text(), new ActorId(actor), at, resolved, records, e.Get(K.Ref).NonBlank() is { } r ? new ActivityRef(r) : null);
        });

        public List<TransitionRecord> Transitions() => Entries(K.Transitions, e =>
            e.Get(K.From).NonBlank() is { } from && e.Get(K.To).NonBlank() is { } to && e.Get(K.Role).NonBlank() is { } role
            && e.Get(K.Actor).NonBlank() is { } actor && e.Get(K.At).Timestamp() is { } at
                ? new TransitionRecord(
                    new StateName(from), new StateName(to), new RoleName(role), new ActorId(actor), at,
                    e.Get(K.Op).NonBlank() is { } op ? new OperationId(op) : null,
                    e.Get(K.Cause).NonBlank() is { } cause ? new WorkItemId(cause) : null)
                : null);

        // A bad entry is dropped and reported blocking: partial history must not pass as complete.
        private List<T> Entries<T>(string key, Func<YamlMappingNode, T?> read)
            where T : class
        {
            var node = note.Get(key);
            if (node.IsNull())
            {
                return [];
            }

            if (node is not YamlSequenceNode seq)
            {
                Malformed($"'{key}' must be a list.");
                return [];
            }

            var entries = new List<T>();
            var index = 0;
            foreach (var entry in seq)
            {
                if (entry is YamlMappingNode map && read(map) is { } value)
                {
                    entries.Add(value);
                }
                else
                {
                    Malformed($"'{key}[{index}]' is unreadable: '{entry.Raw()}'.");
                }

                index++;
            }

            return entries;
        }

        private static List<string>? Strings(YamlNode? node)
        {
            if (node is not YamlSequenceNode seq)
            {
                return null;
            }

            return seq.Select(n => n.Text()).AllOrNull();
        }

        private static List<WorkItemId>? Links(YamlNode node)
        {
            if (node.IsNull())
            {
                return [];
            }

            var texts = node is YamlScalarNode ? [node.Text()] : Strings(node)?.Cast<string?>().ToList();
            if (texts is null)
            {
                return null;
            }

            return texts.Select(Wikilink.TryParse).AllOrNull();
        }
    }
}
