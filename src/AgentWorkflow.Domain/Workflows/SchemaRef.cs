using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Domain.Workflows;

// Opaque; the definition source resolves it, so Domain never sees a JSON Schema type.
public sealed record SchemaRef : NonBlankString
{
    public SchemaRef(string value) : base(value) { }

    public static Outcome<SchemaRef> Create(string? value) => Create(value, v => new SchemaRef(v));
}
