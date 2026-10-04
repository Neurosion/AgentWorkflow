using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Scoping;
using AgentWorkflow.Domain.Workflows;
using Json.Schema;

namespace AgentWorkflow.Infrastructure.Workflows;

// Guard names a definition may use. TryResolve runs at load, so Resolve never meets an unknown guard at submit.
internal sealed class GuardResolver(IReadOnlyDictionary<SchemaRef, JsonSchema> schemas, IGlobMatcher matcher) : IGuardResolver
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
            EntriesGuard.MaxName or EntriesGuard.MinName when guard.Args is [var state, var n] && int.TryParse(n, out var count) && count > 0 =>
                Outcome.Ok<IGuard>(new EntriesGuard(new StateName(state), count, guard.Name == EntriesGuard.MaxName)),
            EntriesGuard.MaxName or EntriesGuard.MinName => Fail($"Guard '{guard.Name}' needs [<state>, <positive count>]; got [{string.Join(", ", guard.Args)}]."),
            PathSetGuard.WithinName or PathSetGuard.OutsideName when guard.Args is [var set] =>
                Outcome.Ok<IGuard>(new PathSetGuard(matcher, set, guard.Name == PathSetGuard.WithinName)),
            PathSetGuard.WithinName or PathSetGuard.OutsideName => Fail($"Guard '{guard.Name}' needs one path-set name; got [{string.Join(", ", guard.Args)}]."),
            OutputSchemaGuard.GuardName when guard.Args is [var path] && schemas.TryGetValue(new SchemaRef(path), out var schema) =>
                Outcome.Ok<IGuard>(new OutputSchemaGuard(schema)),
            OutputSchemaGuard.GuardName => Fail($"Guard '{guard.Name}' needs one output schema loaded with the definition; got [{string.Join(", ", guard.Args)}]."),
            _ => Fail($"Unknown guard '{guard.Name}'; known: {SectionsPresentGuard.GuardName}, {FieldsPresentGuard.GuardName}, {NoUnresolvedGuard.GuardName}, {ParentInGuard.GuardName}, {EntriesGuard.MaxName}, {EntriesGuard.MinName}, {PathSetGuard.WithinName}, {PathSetGuard.OutsideName}, {OutputSchemaGuard.GuardName}."),
        };
    }

    private static Outcome<IGuard> Fail(string message) => Outcome.Fail<IGuard>(new Violation(ViolationCode.Rejected, message, null));
}
