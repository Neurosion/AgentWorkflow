namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT.

// A user-defined command backed by a real child process. The catalog is the allowlist: no shell, no free-form command lines.
// Args are literal elements; "{name}" inside an element is replaced by the validated input value (never re-split, never shell-parsed).
// Every input must full-match its pattern or the call fails with Violation "invalid-input" before anything is spawned.
// Exit code outside OkExitCodes => Violation "command-failed". Stdout over MaxOutputBytes => Violation "output-too-large".
// ExpectOutput: a regex searched for in stdout after an OK exit code; no match (or a match timeout) => Violation "command-failed".
// RejectOutput: a regex searched for in stdout whatever the exit code, checked before the exit code; a match (or a match timeout) => Violation "command-failed".
// ReportLines: a regex; on command-failed (exit code or ExpectOutput) and output-too-large the message gains " matched: " plus the first 20 stdout/stderr lines that match it (300 chars each).
// ProducesJson: stdout must be one JSON value, else Violation "invalid-output". Mapping: object -> IReadOnlyDictionary<string, object?>,
// array -> IReadOnlyList<object?>, integral number -> long, other number -> double, string, bool, null. Without ProducesJson the Value is trimmed stdout text.
// The child gets only EnvAllow variables copied from the parent, plus EnvSet (fixed values; they win over a copied one). Timeout (or the registry default) kills the whole process tree.
public sealed record ProcessCommandDefinition(
    string Name,
    Effect Effect,
    string Executable,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> InputPatterns,
    IReadOnlyList<int> OkExitCodes,
    bool ProducesJson,
    TimeSpan? Timeout = null,
    IReadOnlyList<string>? EnvAllow = null,
    int MaxOutputBytes = 65536,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? EnvSet = null,
    string? ExpectOutput = null,
    OutputRejection? RejectOutput = null,
    string? ReportLines = null);

// A stdout pattern that fails a command, with the text that explains why.
public sealed record OutputRejection(string Pattern, string Message);
