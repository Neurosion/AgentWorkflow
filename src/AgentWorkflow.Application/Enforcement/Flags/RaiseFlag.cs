using AgentWorkflow.Application.Ids;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using AgentWorkflow.Domain.Workflows;

namespace AgentWorkflow.Application.Enforcement.Flags;

public sealed record FlagView(string Flag, string Item);

// Always a way out: no lease, state or reconcile check. The item's only write is its child counter (next-child).
public sealed class RaiseFlag(
    IWriter<WorkItemId, WorkItem> writer,
    ChildIdReservation ids,
    IWorkflowRuntime workflow)
{
    public static readonly SectionName CategorySection = new("Category");
    public static readonly SectionName DescriptionSection = new("Description");

    public async Task<Outcome<FlagView>> RunAsync(string? item, string? category, string? text, CancellationToken ct)
    {
        var blank = new[] { (Name: "category", Value: category), (Name: "text", Value: text) }
            .Where(f => string.IsNullOrWhiteSpace(f.Value))
            .Select(f => new Violation(ViolationCode.SchemaInvalid, $"Flag {f.Name} must not be blank.", f.Name))
            .ToList();
        if (blank.Count > 0)
        {
            return Outcome.Fail<FlagView>(blank);
        }

        var parsed = WorkItemId.Create(item);
        if (parsed is not Outcome<WorkItemId>.Ok { Value: var itemId })
        {
            return Reads.Fail<FlagView>(parsed);
        }

        var flagType = ((Outcome<ItemTypeDefinition>.Ok)workflow.Definition.TypeOf(workflow.Definition.FlagType)).Value;
        if (flagType.IdSuffix is not { } suffix)
        {
            return Outcome.Fail<FlagView>(new Violation(
                ViolationCode.Rejected, $"Flag type '{flagType.Name}' declares no id-suffix.", flagType.Name.Value));
        }

        var reserved = await ids.ReserveAsync(itemId, new Dictionary<string, int> { [suffix] = 1 }, null, ct);
        if (reserved is not Outcome<ChildIdBlock>.Ok { Value: var block })
        {
            return Outcome.Fail<FlagView>(((Outcome<ChildIdBlock>.Failed)reserved).Violations);
        }

        var id = ChildIds.Format(itemId, suffix, block.FirstBySuffix[suffix]);
        var created = WorkItem.Create(
            id,
            flagType.Name,
            text!.Trim().Split('\n')[0].Trim(),
            flagType.Initial,
            itemId,
            origin: null,
            FileScope.Empty,
            [],
            [KeyValuePair.Create(CategorySection, category!.Trim()), KeyValuePair.Create(DescriptionSection, text.Trim())]);
        if (created is not Outcome<WorkItem>.Ok { Value: var flag })
        {
            return Outcome.Fail<FlagView>(((Outcome<WorkItem>.Failed)created).Violations);
        }

        // The reserved number stays a gap on failure; the next flag skips it.
        return await writer.SaveAsync(flag, null, ct) switch
        {
            Outcome<ConcurrencyToken>.Ok => Outcome.Ok(new FlagView(id.Value, itemId.Value)),
            Outcome<ConcurrencyToken>.Failed failed => Outcome.Fail<FlagView>(failed.Violations.Select(Collision)),
            _ => throw new InvalidOperationException("Unknown outcome."),
        };
    }

    // A note already at a freshly reserved id was made outside the counter; the caller may simply raise again.
    private static Violation Collision(Violation v) =>
        v.Code == ViolationCode.AlreadyExists ? new(ViolationCode.PreconditionFailed, v.Message, v.Target) : v;
}
