namespace AgentWorkflow.Application.Commands;

// An input the workflow supplies through `with`. The value must match Pattern in full; optional inputs may be
// absent (or fall back to Default) and can only appear in arguments guarded by a condition on them.
public sealed record InputSpec(string Pattern, bool Required, string? Default)
{
    public bool MustBeSupplied => Required && Default is null;
}

// Include the arguments when the named input is set (Is null) or equals Is; Negate flips it.
public sealed record ArgCondition(string Input, string? Is, bool Negate);

public sealed record ArgSpec(IReadOnlyList<string> Templates, ArgCondition? When);

// Literal Value, else the server variable From (default: Name) copied into the child.
public sealed record EnvVar(string Name, string? Value, string? From);

// One operator-approved command. SkipWhenExists: a path template; the command is skipped when it exists. Args are templates over the input names; each input value must match its
// pattern in full, and the runner never goes through a shell, so a value can't add arguments or operators.
public sealed record CommandSpec(
    string Name,
    string Executable,
    IReadOnlyList<ArgSpec> Args,
    IReadOnlyDictionary<string, InputSpec> Inputs,
    string? WorkingDirectory,
    TimeSpan Timeout,
    int MaxOutput,
    string? Records,
    IReadOnlyList<EnvVar> Env,
    string? SkipWhenExists = null);
