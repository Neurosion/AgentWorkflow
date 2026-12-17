namespace AgentWorkflow.Application.Primitives;

public abstract record NonBlankString
{
    private protected NonBlankString(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    public string Value { get; }

    public sealed override string ToString() => Value;

    // Untrusted input (store, tool args) gets a violation, not an exception.
    protected static Outcome<T> Create<T>(string? value, Func<string, T> factory) =>
        string.IsNullOrWhiteSpace(value)
            ? Outcome.Fail<T>(new Violation(ViolationCode.Rejected, $"{typeof(T).Name} must not be blank.", typeof(T).Name))
            : Outcome.Ok(factory(value));
}
