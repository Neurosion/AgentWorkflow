namespace AgentWorkflow.Domain.Workflows;

public sealed record GuardRef
{
    public GuardRef(string name, IReadOnlyList<string> args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(args);
        Name = name;
        Args = args;
    }

    public string Name { get; }

    public IReadOnlyList<string> Args { get; }
}
