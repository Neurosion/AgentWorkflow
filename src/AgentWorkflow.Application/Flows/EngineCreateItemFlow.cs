using System.Text.Json;
using AgentWorkflow.Application.Views;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Planning;

namespace AgentWorkflow.Application.Flows;

// What a type's `create:` offers: who may file it, the input it takes, the state the item starts in.
public sealed record CreateOffer(string Type, IReadOnlyList<string> Roles, MoveRequires? Requires, string Initial)
{
    // The create actions of a definition: the ones that leave the pseudo state of an item not yet made.
    public static IReadOnlyList<CreateOffer> Of(IReadOnlyList<ActionDefinition> actions, IReadOnlyDictionary<string, string> initials) =>
        [.. actions.Where(a => a.From == WorkflowEvents.NewState && a.On.Name == WorkflowEvents.Create && a.Type is not null)
            .Select(a => new CreateOffer(a.Type!, a.Roles, Requirements.Of(a), initials.GetValueOrDefault(a.Type!, "")))];
}

// create_item through the engine: the argument is the item type, the creator is the call's actor, the id comes from the store's counter.
// The role check comes first so a role that may not file learns nothing of the input's shape; the engine then judges the output.
public sealed class EngineCreateItemFlow(ItemCreation creation, IReadOnlyList<CreateOffer> offers, IActorContext session) : ICreateItemFlow
{
    public async Task<Outcome<CreateItemView>> RunAsync(string? name, JsonElement output, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
            return Outcome.Fail<CreateItemView>(new Violation(ViolationCode.Rejected, "An item type is required.", "name"));
        if (output.ValueKind != JsonValueKind.Object)
            return Outcome.Fail<CreateItemView>(new Violation(ViolationCode.SchemaInvalid, $"The create input must be a JSON object, not {output.ValueKind}.", "output"));

        var (role, actor) = (session.Actor.Role.Value, session.Actor.Id.Value);
        var offer = offers.FirstOrDefault(o => o.Type == name);
        if (offer is null)
        {
            var usable = offers.Where(o => o.Roles.Contains(role)).Select(o => o.Type);
            return Outcome.Fail<CreateItemView>(new Violation(ViolationCode.NotFound, $"No creatable type '{name}' for role '{role}'; usable: [{string.Join(", ", usable)}].", name));
        }
        if (!offer.Roles.Contains(role))
            return Outcome.Fail<CreateItemView>(new Violation(ViolationCode.RoleDenied, $"Role '{role}' may not create type '{name}'.", name));

        var plain = (IReadOnlyDictionary<string, object?>)(EngineViews.Plain(output) as Dictionary<string, object?> ?? []);
        var made = await creation.Create(offer.Type, role, actor, plain, ct);
        return made.IsOk
            ? Outcome.Ok(new CreateItemView(made.Value!.Id, offer.Type, offer.Initial))
            : Outcome<CreateItemView>.Fail(made.Violation!);
    }
}
