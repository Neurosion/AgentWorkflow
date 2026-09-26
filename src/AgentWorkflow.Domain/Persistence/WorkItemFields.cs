using System.Globalization;
using AgentWorkflow.Domain.WorkItems;

namespace AgentWorkflow.Domain.Persistence;

public static class WorkItemFields
{
    public static readonly Field<WorkItem> Id = new("id", w => [w.Id.Value]);
    public static readonly Field<WorkItem> Type = new("type", w => [w.Type.Value]);
    public static readonly Field<WorkItem> Parent = new("parent", w => w.Parent is { } p ? [p.Value] : []);
    public static readonly Field<WorkItem> Title = new("title", w => [w.Title]);
    public static readonly Field<WorkItem> Status = new("status", w => [w.State.Value]);
    public static readonly Field<WorkItem> Owner = new("owner", w => w.Lease is { } l ? [l.Owner.Value] : []);
    public static readonly Field<WorkItem> Priority = new("priority", w => w.Priority is { } p ? [p.ToString(CultureInfo.InvariantCulture)] : []);
    public static readonly Field<WorkItem> Assignee = new("assignee", w => w.Assignee is { } a ? [a.Value] : []);
    public static readonly Field<WorkItem> Tags = new("tags", w => w.Tags);

    public static IReadOnlyList<Field<WorkItem>> All { get; } = [Id, Type, Parent, Title, Status, Owner, Priority, Assignee, Tags];
}
