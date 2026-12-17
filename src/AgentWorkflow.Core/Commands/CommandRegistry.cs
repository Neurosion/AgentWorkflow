using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

public sealed class CommandRegistry : ICommandRegistry
{
    private static readonly TimeSpan FallbackTimeout = TimeSpan.FromSeconds(30);

    private readonly IReadOnlyDictionary<string, CommandSpec> _specs;
    private readonly TimeSpan _defaultTimeout;

    private CommandRegistry(IReadOnlyDictionary<string, CommandSpec> specs, TimeSpan defaultTimeout)
    {
        _specs = specs;
        _defaultTimeout = defaultTimeout;
    }

    public static Outcome<ICommandRegistry> Build(IEnumerable<ICommandSource> sources, TimeSpan? defaultTimeout = null)
    {
        var specs = new Dictionary<string, CommandSpec>(StringComparer.Ordinal);
        foreach (var spec in sources.SelectMany(s => s.Specs()))
        {
            if (!specs.TryAdd(spec.Name, spec))
                return Outcome<ICommandRegistry>.Fail("duplicate-command", $"Duplicate command '{spec.Name}'.");
        }
        return new Outcome<ICommandRegistry>.Ok(new CommandRegistry(specs, defaultTimeout ?? FallbackTimeout));
    }

    public Outcome<CommandSpec> Find(string name) =>
        _specs.TryGetValue(name, out var spec)
            ? new Outcome<CommandSpec>.Ok(spec)
            : Outcome<CommandSpec>.Fail("unknown-command", $"Unknown command '{name}'.");

    public async Task<Outcome<CommandResult>> Invoke(string name, CommandContext context, CancellationToken ct)
    {
        var found = Find(name);
        if (!found.IsOk) return Outcome<CommandResult>.Fail(found.Violation!);

        var spec = found.Value!;
        var timeout = spec.Timeout ?? _defaultTimeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return await spec.Run(context, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Outcome<CommandResult>.Fail("command-timeout", $"Command '{name}' timed out after {timeout}.");
        }
    }
}
