namespace AgentWorkflow.Domain.Primitives;

// Open set: unknown values are legal (custom), never a parse failure.
public abstract record KindValue : NonBlankString
{
    private protected KindValue(string value) : base(value) { }

    private protected abstract IEnumerable<KindValue> Known { get; }

    public bool IsCustom => !Known.Contains(this);
}
