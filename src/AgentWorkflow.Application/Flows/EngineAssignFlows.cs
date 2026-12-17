using AgentWorkflow.Application.Views;
using AgentWorkflow.Application.Scoping;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Flows;

// assign through the store: one token-checked write of the assignee pin. State and lease are untouched, and there is no reconcile
// gate: assign is how a hand-edited unknown assignee gets repaired.
public sealed class EngineAssignFlow(IStateStore store, EngineAccess access) : IAssignFlow
{
    public async Task<Outcome<AssignView>> RunAsync(string? item, string? assignee, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item))
            return Outcome<AssignView>.Fail(new Violation(ViolationCode.Rejected, "A work item id is required.", "item"));
        var fetched = await store.Fetch(item, ct);
        if (!fetched.IsOk) return Outcome<AssignView>.Fail(fetched.Violation!);
        if (fetched.Value is not { } found)
            return Outcome<AssignView>.Fail(new Violation(ViolationCode.NotFound, $"Work item '{item}' was not found.", item));
        var type = found.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "";
        var role = string.IsNullOrWhiteSpace(assignee) ? null : assignee.Trim();
        if (role is not null && !access.Assignable(type).Contains(role))
            return Outcome<AssignView>.Fail(new Violation(ViolationCode.Rejected, $"'{role}' is not a role owning a stage of type '{type}'.", role));

        var written = await store.Apply(found.Id, found.Token, [new SetField(LeaseFields.Assignee, role)], ct);
        return written.IsOk ? Outcome.Ok(new AssignView(found.Id, role)) : Outcome<AssignView>.Fail(written.Violation!);
    }
}

// check_file_scope over the stored item: the type carries a scope, the actor holds a live lease, and the path matches a glob.
public sealed class EngineFileScopeFlow(IStateStore store, IItemIndex index, DefinitionReads reads, IActorContext session, IClock clock) : IFileScopeFlow
{
    public async Task<Outcome<FileScopeView>> RunAsync(string? item, string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item))
            return Outcome<FileScopeView>.Fail(new Violation(ViolationCode.Rejected, "A work item id is required.", "item"));
        var fetched = await store.Fetch(item, ct);
        if (!fetched.IsOk) return Outcome<FileScopeView>.Fail(fetched.Violation!);
        return fetched.Value is { } found
            ? Check(found, path)
            : Outcome<FileScopeView>.Fail(new Violation(ViolationCode.NotFound, $"Work item '{item}' was not found.", item));
    }

    public async Task<Outcome<FileScopeView>> RunForClaimAsync(string? path, CancellationToken ct)
    {
        var actor = session.Actor.Id.Value;
        var held = new List<ItemSnapshot>();
        foreach (var type in reads.FileScopeTypes ?? [])
        {
            var filter = new ItemFilter(Fields: new Dictionary<string, object?> { [HierarchyFields.Type] = type, [LeaseFields.ClaimedBy] = actor });
            held.AddRange((await index.Find(filter, ct)).Where(i => Holds(i, actor)));
        }

        return held switch
        {
            [var claimed] => Check(claimed, path),
            [] => Outcome<FileScopeView>.Fail(new Violation(ViolationCode.NoFileScope, $"'{actor}' holds no live lease on a file-scoped item.", actor)),
            _ => Outcome<FileScopeView>.Fail(new Violation(
                ViolationCode.NoFileScope, $"'{actor}' holds several file-scoped items ({string.Join(", ", held.Select(h => h.Id))}); the claim is ambiguous.", actor)),
        };
    }

    private bool Holds(ItemSnapshot item, string actor) =>
        item.Fields.GetValueOrDefault(LeaseFields.ClaimedBy) as string == actor && EngineViews.LeaseExpires(item) is { } until && until > clock.UtcNow;

    private Outcome<FileScopeView> Check(ItemSnapshot item, string? path)
    {
        var normalized = ScopeCommands.Normalize(path ?? "");
        if (!normalized.IsOk) return Outcome<FileScopeView>.Fail(normalized.Violation!);
        var type = item.Fields.GetValueOrDefault(HierarchyFields.Type) as string ?? "";
        var scope = ScopeCommands.Globs(item, reads.FileScopePart(type));
        if (!scope.IsOk || reads.FileScopeTypes?.Contains(type) != true || scope.Value!.Globs.Count == 0)
            return NoScope(item, $"Item '{item.Id}' declares no file scope.");
        var actor = session.Actor.Id.Value;
        if (!Holds(item, actor)) return NoScope(item, $"'{actor}' holds no live lease on item '{item.Id}'.");
        return ScopeCommands.Matches(scope.Value.Globs, normalized.Value!)
            ? Outcome.Ok(new FileScopeView(item.Id, normalized.Value!))
            : Outcome<FileScopeView>.Fail(new Violation(
                ViolationCode.OutOfScope, $"Path '{normalized.Value}' is outside item '{item.Id}' scope: {string.Join(", ", scope.Value.Globs)}.", normalized.Value));
    }

    private static Outcome<FileScopeView> NoScope(ItemSnapshot item, string message) =>
        Outcome<FileScopeView>.Fail(new Violation(ViolationCode.NoFileScope, message, item.Id));
}

// get_role_tools over the definition's access rules: the same source as the gate on every call.
public sealed class EngineRoleToolsFlow(EngineAccess access) : IRoleToolsFlow
{
    public Task<Outcome<RoleToolsView>> RunAsync(string? role, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            var all = access.Roles.Order(StringComparer.Ordinal).Select(r => new RoleToolsEntry(r, [.. access.For(r).Order(StringComparer.Ordinal)]));
            return Task.FromResult(Outcome.Ok(new RoleToolsView([.. all])));
        }

        var named = role.Trim();
        return Task.FromResult(access.Roles.Contains(named)
            ? Outcome.Ok(new RoleToolsView([new RoleToolsEntry(named, [.. access.For(named).Order(StringComparer.Ordinal)])]))
            : Outcome<RoleToolsView>.Fail(new Violation(ViolationCode.NotFound, $"'{role}' is not a role of this workflow.", role)));
    }
}
