using System.Text.Json;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Domain.Policy;

// Output map → WorkItem commands. Validates everything first, so a failure issues zero commands.
// `activities`, `relations` and `tasks` are reserved parts: present but undeclared → schema-invalid.
// Other fields are section fields or schema-only (e.g. a `when` field) and belong to the output-schema guard.
public static class OutputApplier
{
    public const string ActivitiesPart = "activities";
    public const string RelationsPart = "relations";
    public const string TasksPart = "tasks";

    public static Outcome<WorkItem> Apply(
        WorkflowDefinition def,
        StageDefinition stage,
        WorkItem item,
        StageOutput output,
        ActorId actor,
        DateTimeOffset now,
        TaskId? task = null)
    {
        var plan = new Plan();
        var scope = TaskScope(stage, item, task, plan);
        if (scope is { Valid: true })
        {
            Resolves(stage, item, scope.Task, now, plan);
        }

        Sections(stage, output, plan);
        if (scope is { Valid: true })
        {
            Activities(stage, output, actor, now, scope.Task, plan);
        }

        Relations(stage, output, plan);
        Tasks(def, stage, item, output, plan);

        if (plan.Violations.Count > 0)
        {
            return Outcome.Fail<WorkItem>(plan.Violations);
        }

        plan.Commands.ForEach(command => command(item));
        return Outcome.Ok(item);
    }

    private static (bool Valid, TaskId? Task) TaskScope(StageDefinition stage, WorkItem item, TaskId? task, Plan plan)
    {
        if (stage.Unit != WorkUnit.Task)
        {
            return (true, null);
        }

        if (task is null)
        {
            plan.Fail(ViolationCode.Rejected, $"Task stage '{stage.State}' output needs the actor's held task.", stage.State.Value);
            return (false, null);
        }

        if (item.Tasks.All(t => t.Id != task))
        {
            plan.Fail(ViolationCode.NotFound, $"Task '{task}' not found.", task.Value);
            return (false, null);
        }

        return (true, task);
    }

    // Before appends, so this submit's own activities are never resolved by it.
    private static void Resolves(StageDefinition stage, WorkItem item, TaskId? task, DateTimeOffset now, Plan plan)
    {
        for (var i = 0; i < item.Activities.Count; i++)
        {
            var a = item.Activities[i];
            if (a.Task == task && !a.IsResolved && stage.Output.Resolves.Contains(a.Kind))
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

    private static void Activities(StageDefinition stage, StageOutput output, ActorId actor, DateTimeOffset now, TaskId? task, Plan plan)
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
            plan.Commands.Add(w => w.AppendActivity(kind, outcome, note, actor, now, task));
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

    private static void Tasks(WorkflowDefinition def, StageDefinition stage, WorkItem item, StageOutput output, Plan plan)
    {
        if (Part(output, TasksPart, stage.Output.Tasks, JsonValueKind.Array, plan) is not { } list)
        {
            return;
        }

        if (EntryStatus(def) is not { } entry)
        {
            plan.Fail(ViolationCode.SchemaInvalid, "The definition declares no task states.", TasksPart);
            return;
        }

        var i = 0;
        foreach (var element in list.EnumerateArray())
        {
            var target = $"{TasksPart}[{i++}]";
            if (ParseTask(element, entry) is not { } parsed)
            {
                plan.Fail(ViolationCode.SchemaInvalid, "Task needs 'id', 'title', repo-relative 'scope' globs and 'depends-on' [{item, task?}].", target);
                continue;
            }

            var existing = item.Tasks.FirstOrDefault(t => t.Id == parsed.Id);
            if (existing is not null && existing.Status != entry)
            {
                plan.Fail(ViolationCode.Rejected, $"Task '{existing.Id}' is '{existing.Status}', past '{entry}'; it can't be changed.", existing.Id.Value);
                continue;
            }

            var upserted = existing is null
                ? parsed
                : existing with { Title = parsed.Title, Scope = parsed.Scope, DependsOn = parsed.DependsOn };
            plan.Commands.Add(w => w.UpsertTask(upserted));
        }
    }

    // New tasks start where the first task stage claims them.
    private static StateName? EntryStatus(WorkflowDefinition def) =>
        def.Stages.Select(s => s.Tasks?.EntryStatus).FirstOrDefault(s => s is not null)
        ?? def.TaskStates.Statuses.FirstOrDefault();

    private static PipelineTask? ParseTask(JsonElement element, StateName status)
    {
        if (Text(element, "id") is not { } id || Text(element, "title") is not { } title)
        {
            return null;
        }

        var globs = Optional(element, "scope", Texts);
        var deps = Optional(element, "depends-on", Dependencies);
        if (globs is null || deps is null || FileScope.Create(globs) is not Outcome<FileScope>.Ok scope)
        {
            return null;
        }

        return new PipelineTask(new TaskId(id), title, status, scope.Value, deps);
    }

    private static List<TaskDependency>? Dependencies(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var deps = new List<TaskDependency>();
        foreach (var entry in list.EnumerateArray())
        {
            if (Text(entry, "item") is not { } dependencyItem)
            {
                return null;
            }

            var task = Text(entry, "task");
            var hasTask = entry.TryGetProperty("task", out var raw) && raw.ValueKind != JsonValueKind.Null;
            if (hasTask && task is null)
            {
                return null;
            }

            deps.Add(new TaskDependency(new WorkItemId(dependencyItem), task is null ? null : new TaskId(task)));
        }

        return deps;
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

    private static T? Optional<T>(JsonElement obj, string name, Func<JsonElement, T?> parse)
        where T : class, new() =>
        obj.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? parse(value) : new T();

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
