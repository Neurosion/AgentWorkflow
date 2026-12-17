namespace AgentWorkflow.Core.Contracts;

// A refusal: a stable machine code, a message the caller can act on, and optionally what it is about (an item id, a path, a name).
// Refusal: a false guard (whatever its code). A claim scan skips such a candidate and goes on instead of failing.
public sealed record Violation(string Code, string Message, string? Target = null, bool Refusal = false)
{
    public string Code { get; } = string.IsNullOrWhiteSpace(Code)
        ? throw new ArgumentException("A violation needs a code.", nameof(Code))
        : Code;

    // The definition rules (guard or link names) that refused: identifiers only, never values. Null when no rule is known.
    public IReadOnlyList<string>? Rules { get; init; }

    public string Message { get; } = Message ?? throw new ArgumentNullException(nameof(Message));
}
