using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Json.Schema;

namespace AgentWorkflow.Infrastructure.Workflows;

// Guard names a definition may use. TryResolve runs at load, so Resolve never meets an unknown guard at submit.
internal sealed class GuardResolver(IReadOnlyDictionary<SchemaRef, JsonSchema> schemas) : IGuardResolver
{
    public IGuard Resolve(GuardRef guard) => TryResolve(guard) switch
    {
        Outcome<IGuard>.Ok ok => ok.Value,
        Outcome<IGuard>.Failed failed => throw new InvalidOperationException(failed.Violations[0].Message),
        _ => throw new InvalidOperationException("Unknown outcome."),
    };

    public Outcome<IGuard> TryResolve(GuardRef guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        return guard.Name switch
        {
            SectionsPresentGuard.GuardName => Outcome.Ok<IGuard>(new SectionsPresentGuard([.. guard.Args.Select(a => new SectionName(a))])),
            FieldsPresentGuard.GuardName => Outcome.Ok<IGuard>(new FieldsPresentGuard(guard.Args)),
            NoUnresolvedGuard.GuardName => Outcome.Ok<IGuard>(new NoUnresolvedGuard([.. guard.Args.Select(a => new ActivityKind(a))])),
            ParentInGuard.GuardName => Outcome.Ok<IGuard>(new ParentInGuard([.. guard.Args.Select(a => new StateName(a))])),
            OutputSchemaGuard.GuardName when guard.Args is [var path] && schemas.TryGetValue(new SchemaRef(path), out var schema) =>
                Outcome.Ok<IGuard>(new OutputSchemaGuard(schema)),
            OutputSchemaGuard.GuardName => Fail($"Guard '{guard.Name}' needs one output schema loaded with the definition; got [{string.Join(", ", guard.Args)}]."),
            _ => Fail($"Unknown guard '{guard.Name}'; known: {SectionsPresentGuard.GuardName}, {FieldsPresentGuard.GuardName}, {NoUnresolvedGuard.GuardName}, {ParentInGuard.GuardName}, {OutputSchemaGuard.GuardName}."),
        };
    }

    private static Outcome<IGuard> Fail(string message) => Outcome.Fail<IGuard>(new Violation(ViolationCode.Rejected, message, null));
}
