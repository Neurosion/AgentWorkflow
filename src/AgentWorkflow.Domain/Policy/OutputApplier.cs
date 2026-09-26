using System.Text.Json;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Output map → WorkItem commands. Validates everything first, so a failure issues zero commands.
// `activities` and `relations` are reserved parts: present but undeclared → schema-invalid.
// Other fields are section fields or schema-only (e.g. a `when` field) and belong to the output-schema guard.
public static class OutputApplier
{
    public const string ActivitiesPart = "activities";
    public const string RelationsPart = "relations";

    public static Outcome<WorkItem> Apply(
        StageDefinition stage,
        WorkItem item,
        StageOutput output,
        ActorId actor,
        DateTimeOffset now)
    {
        var plan = new Plan();
        Resolves(stage, item, now, plan);
        Sections(stage, output, plan);
        Activities(stage, output, actor, now, plan);
        Relations(stage, output, plan);

        if (plan.Violations.Count > 0)
        {
            return Outcome.Fail<WorkItem>(plan.Violations);
        }

        plan.Commands.ForEach(command => command(item));
        return Outcome.Ok(item);
    }

    // Before appends, so this submit's own activities are never resolved by it.
    private static void Resolves(StageDefinition stage, WorkItem item, DateTimeOffset now, Plan plan)
    {
        for (var i = 0; i < item.Activities.Count; i++)
        {
            var a = item.Activities[i];
            if (!a.IsResolved && stage.Output.Resolves.Contains(a.Kind))
            {
                var index = i;
                plan.Commands.Add(w => w.ResolveActivity(index, now));
            }
        }
    }

    private static void Sections(StageDefinition stage, StageOutput output, Plan plan)
    {
        foreach (var (field, section) in stage.Output.Sections)
        {
            if (!output.TryGet(field, out var value))
            {
                continue;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                plan.Fail(ViolationCode.SchemaInvalid, $"Section field '{field}' must be a string.", field);
                continue;
            }

            var content = value.GetString()!;
            plan.Commands.Add(w => w.ReplaceSection(section, content));
        }
    }

    private static void Activities(StageDefinition stage, StageOutput output, ActorId actor, DateTimeOffset now, Plan plan)
    {
        if (Part(output, ActivitiesPart, stage.Output.Activities.Count > 0, JsonValueKind.Array, plan) is not { } list)
        {
            return;
        }

        var i = 0;
        foreach (var entry in list.EnumerateArray())
        {
            var target = $"{ActivitiesPart}[{i++}]";
            var kind = Text(entry, "kind") is { } k ? new ActivityKind(k) : null;
            var outcome = Text(entry, "outcome") is { } o ? new ActivityOutcome(o) : null;
            if (kind is null || outcome is null || !stage.Output.Activities.Contains(kind))
            {
                plan.Fail(ViolationCode.SchemaInvalid, $"Activity needs 'kind' in [{string.Join(", ", stage.Output.Activities)}] and an 'outcome'.", target);
                continue;
            }

            var note = Text(entry, "note");
            plan.Commands.Add(w => w.AppendActivity(kind, outcome, note, actor, now));
        }
    }

    private static void Relations(StageDefinition stage, StageOutput output, Plan plan)
    {
        if (Part(output, RelationsPart, stage.Output.Relations.Count > 0, JsonValueKind.Object, plan) is not { } map)
        {
            return;
        }

        foreach (var property in map.EnumerateObject())
        {
            var target = $"{RelationsPart}.{property.Name}";
            var kind = string.IsNullOrWhiteSpace(property.Name) ? null : new RelationKind(property.Name);
            var ids = Texts(property.Value);
            if (kind is null || !stage.Output.Relations.Contains(kind) || ids is null)
            {
                plan.Fail(ViolationCode.SchemaInvalid, $"Relations need a kind in [{string.Join(", ", stage.Output.Relations)}] and a list of ids.", target);
                continue;
            }

            var targets = ids.Select(id => new WorkItemId(id)).ToList();
            plan.Commands.Add(w => w.SetRelations(kind, targets));
        }
    }

    private static JsonElement? Part(StageOutput output, string name, bool declared, JsonValueKind kind, Plan plan)
    {
        if (!output.TryGet(name, out var value))
        {
            return null;
        }

        if (!declared)
        {
            plan.Fail(ViolationCode.SchemaInvalid, $"Stage output part '{name}' is not declared for this stage.", name);
            return null;
        }

        if (value.ValueKind != kind)
        {
            plan.Fail(ViolationCode.SchemaInvalid, $"Stage output part '{name}' must be a JSON {kind}.", name);
            return null;
        }

        return value;
    }

    private static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static List<string>? Texts(JsonElement list) =>
        list.ValueKind == JsonValueKind.Array
        && list.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
            ? list.EnumerateArray().Select(e => e.GetString()!).ToList()
            : null;

    private sealed class Plan
    {
        public List<Violation> Violations { get; } = [];

        public List<Action<WorkItem>> Commands { get; } = [];

        public void Fail(ViolationCode code, string message, string target) => Violations.Add(new(code, message, target));
    }
}
