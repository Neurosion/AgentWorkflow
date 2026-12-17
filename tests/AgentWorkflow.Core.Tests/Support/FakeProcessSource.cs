namespace AgentWorkflow.Core.Tests;

// Test double. Simulates catalog-defined process commands: name, declared effect, handler, optional delay and timeout. 
public sealed record FakeProcess(string Name, Effect Effect, Func<CommandContext, object?> Handler, TimeSpan? Delay = null, TimeSpan? Timeout = null);

public sealed class FakeProcessSource(IEnumerable<FakeProcess> processes) : ICommandSource
{
    public IEnumerable<CommandSpec> Specs() => (processes ?? []).Select(ToSpec);

    private static CommandSpec ToSpec(FakeProcess p) =>
        new(p.Name, p.Effect, p.Timeout, async (c, ct) =>
        {
            if (p.Delay is { } d) await Task.Delay(d, ct);
            return new Outcome<CommandResult>.Ok(new CommandResult(p.Handler(c)));
        });
}
