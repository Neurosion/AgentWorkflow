namespace AgentWorkflow.Domain.Persistence;

// Name is the store-facing key (capabilities, query translation); Read serves in-memory evaluation.
public sealed record Field<T>(string Name, Func<T, IEnumerable<string>> Read)
{
    public string Name { get; } = !string.IsNullOrWhiteSpace(Name) ? Name : throw new ArgumentException("Name must not be blank.", nameof(Name));

    public Func<T, IEnumerable<string>> Read { get; } = Read ?? throw new ArgumentNullException(nameof(Read));
}
