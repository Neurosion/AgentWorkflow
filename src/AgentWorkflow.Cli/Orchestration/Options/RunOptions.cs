

namespace AgentWorkflow.Cli.Orchestration.Options;

// Bound from the `Run` config section. Mutable so the configuration binder can fill it;
// treat as read-only once Validate has passed. Names no role, state or trigger: all of it is data.
public sealed class RunOptions
{
    public const string Section = "Run";

    public const string SameAccount = "same-account";
    public const string Sandbox = "sandbox";

    // `same-account` (default): agents share the minting user's OS account, so setup warns about the key file even when it is encrypted.
    // `sandbox`: the operator declares the agents run in their own container, VM or OS account; aw cannot detect that.
    public string Isolation { get; set; } = SameAccount;

    public Dictionary<string, AgentOptions> Agents { get; set; } = [];

    public Dictionary<string, RoleOptions> Roles { get; set; } = [];

    public int MaxConcurrent { get; set; } = 1;

    public LimitOptions Limits { get; set; } = new();

    // Which ready items the run may start; unset members admit everything.
    public FilterOptions Filter { get; set; } = new();

    // Exact cap on launches in this run (each retry counts); null = none.
    public int? MaxLaunches { get; set; }

    // Soft run-wide cap: no new launch once the counted tokens of finished agents reach it. Running agents are not
    // stopped. Counted for cli agents only; acp reports context in use, not usage.
    public long? MaxTotalTokens { get; set; }

    public RetryOptions Retry { get; set; } = new();

    // Off: attempt counters live in memory and reset on restart. On: the launcher rebuilds them from the run log.
    public bool ResumeCounters { get; set; }

    public HeartbeatOptions Heartbeat { get; set; } = new();

    public EscalationOptions Escalation { get; set; } = new();

    public PromptOptions Prompt { get; set; } = new();

    public StopOptions Stop { get; set; } = new();

    public LogOptions Log { get; set; } = new();

    // Reports every problem at once, each targeted at its config path.
    public Outcome<RunOptions> Validate()
    {
        var violations = new List<Violation>();

        if (Isolation is not (SameAccount or Sandbox))
        {
            violations.Add(Invalid("Run:Isolation", $"Isolation must be {SameAccount} or {Sandbox}, was '{Isolation}'."));
        }

        if (MaxConcurrent <= 0)
        {
            violations.Add(Invalid("Run:MaxConcurrent", $"MaxConcurrent must be greater than 0, was {MaxConcurrent}."));
        }

        if (Retry.Max < 0)
        {
            violations.Add(Invalid("Run:Retry:Max", $"Retry:Max must be 0 or more, was {Retry.Max}."));
        }

        if (Heartbeat.Fraction is <= 0 or >= 1)
        {
            violations.Add(Invalid("Run:Heartbeat:Fraction", $"Heartbeat:Fraction must be between 0 and 1 exclusive, was {Heartbeat.Fraction}."));
        }

        violations.AddRange(Limits.Validate("Run:Limits"));

        if (MaxLaunches is <= 0)
        {
            violations.Add(Invalid("Run:MaxLaunches", $"MaxLaunches must be greater than 0, was {MaxLaunches}."));
        }

        if (MaxTotalTokens is <= 0)
        {
            violations.Add(Invalid("Run:MaxTotalTokens", $"MaxTotalTokens must be greater than 0, was {MaxTotalTokens}."));
        }

        violations.AddRange(Filter.Validate("Run:Filter"));

        foreach (var (name, agent) in Agents)
        {
            if (string.IsNullOrWhiteSpace(agent.Command))
            {
                violations.Add(Invalid($"Run:Agents:{name}:Command", $"Agent '{name}' needs a Command."));
            }
        }

        foreach (var (role, options) in Roles)
        {
            if (options.MaxConcurrent is <= 0)
            {
                violations.Add(Invalid($"Run:Roles:{role}:MaxConcurrent", $"Role '{role}' MaxConcurrent must be greater than 0, was {options.MaxConcurrent}."));
            }

            if (!Agents.ContainsKey(options.Agent))
            {
                violations.Add(Invalid($"Run:Roles:{role}:Agent", $"Role '{role}' maps to unknown agent '{options.Agent}'."));
            }

            violations.AddRange(options.Limits?.Validate($"Run:Roles:{role}:Limits") ?? []);
        }

        violations.AddRange(ValidatePrompt(Prompt, "Run:Prompt"));
        foreach (var (role, options) in Roles)
        {
            if (options.Prompt is not null)
            {
                violations.AddRange(ValidatePrompt(options.Prompt, $"Run:Roles:{role}:Prompt"));
            }
        }

        return violations.Count == 0 ? Outcome.Ok(this) : Outcome.Fail<RunOptions>(violations);
    }

    // An unmapped role fails here so the caller can name it before launching anything.
    public Outcome<ResolvedAgent> AgentFor(string role)
    {
        if (Roles.TryGetValue(role, out var mapping) && Agents.TryGetValue(mapping.Agent, out var agent))
        {
            return Outcome.Ok(new ResolvedAgent(mapping.Agent, agent));
        }

        return Outcome.Fail<ResolvedAgent>(new Violation(ViolationCode.NotFound, $"Role '{role}' has no agent mapped under Run:Roles.", role));
    }

    // Role limits override the global ones field by field.
    public LimitOptions LimitsFor(string role) =>
        Roles.TryGetValue(role, out var mapping) && mapping.Limits is { } own ? own.OverlayOn(Limits) : Limits;

    // Role template (inline or file), else the global one, else null (caller applies the built-in default). Blank counts as unset.
    // A file is read once and kept; Validate reads it first and reports a failure, so a refused run never gets here.
    public string? TemplateFor(string role)
    {
        if (Roles.TryGetValue(role, out var mapping) && mapping.Prompt is { } own && TemplateOf(own) is { } roleText)
        {
            return roleText;
        }

        return TemplateOf(Prompt);
    }

    private string? TemplateOf(PromptOptions prompt)
    {
        if (!string.IsNullOrWhiteSpace(prompt.Template))
        {
            return prompt.Template;
        }

        return string.IsNullOrWhiteSpace(prompt.TemplateFile) ? null : ReadTemplate(prompt.TemplateFile) is Outcome<string>.Ok { Value: var text } ? text : null;
    }

    private Outcome<string> ReadTemplate(string path)
    {
        lock (_templates)
        {
            if (_templates.TryGetValue(path, out var cached))
            {
                return Outcome.Ok(cached);
            }

            try
            {
                var text = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return Outcome.Fail<string>(new Violation(ViolationCode.Rejected, $"Template file '{path}' is empty.", path));
                }

                _templates[path] = text;
                return Outcome.Ok(text);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Outcome.Fail<string>(new Violation(ViolationCode.Rejected, $"Template file '{path}' cannot be read: {e.Message}", path));
            }
        }
    }

    private readonly Dictionary<string, string> _templates = [];

    private IEnumerable<Violation> ValidatePrompt(PromptOptions prompt, string path)
    {
        var hasInline = !string.IsNullOrWhiteSpace(prompt.Template);
        var hasFile = !string.IsNullOrWhiteSpace(prompt.TemplateFile);
        if (hasInline && hasFile)
        {
            yield return Invalid($"{path}:TemplateFile", "Set Template or TemplateFile, not both.");
        }
        else if (hasFile && ReadTemplate(prompt.TemplateFile!) is Outcome<string>.Failed failed)
        {
            yield return Invalid($"{path}:TemplateFile", failed.Violations[0].Message);
        }

        foreach (var name in prompt.Variables.Keys.Where(k => string.IsNullOrWhiteSpace(k)))
        {
            yield return Invalid($"{path}:Variables", "A prompt variable needs a name.");
        }
    }

    private static Violation Invalid(string target, string message) => new(ViolationCode.Rejected, message, target);
}

public sealed class AgentOptions
{
    public string Kind { get; set; } = "";

    public string Command { get; set; } = "";

    public List<string> Args { get; set; } = [];
}

public sealed class RoleOptions
{
    public string Agent { get; set; } = "";

    // Null: bounded by the global cap only.
    public int? MaxConcurrent { get; set; }

    public LimitOptions? Limits { get; set; }

    // Null or blank template: the role uses the global prompt template.
    public PromptOptions? Prompt { get; set; }
}

public sealed class LimitOptions
{
    public TimeSpan? WallClock { get; set; }

    public int? MaxTurns { get; set; }

    public long? MaxTokens { get; set; }

    public LimitOptions OverlayOn(LimitOptions baseline) => new()
    {
        WallClock = WallClock ?? baseline.WallClock,
        MaxTurns = MaxTurns ?? baseline.MaxTurns,
        MaxTokens = MaxTokens ?? baseline.MaxTokens,
    };

    internal IEnumerable<Violation> Validate(string path)
    {
        if (WallClock is { } wall && wall <= TimeSpan.Zero)
        {
            yield return new(ViolationCode.Rejected, $"WallClock must be greater than 0, was {wall}.", $"{path}:WallClock");
        }

        if (MaxTurns is <= 0)
        {
            yield return new(ViolationCode.Rejected, $"MaxTurns must be greater than 0, was {MaxTurns}.", $"{path}:MaxTurns");
        }

        if (MaxTokens is <= 0)
        {
            yield return new(ViolationCode.Rejected, $"MaxTokens must be greater than 0, was {MaxTokens}.", $"{path}:MaxTokens");
        }
    }
}

// Empty Items/Types and null PriorityAtMost admit everything; the set members combine with AND.
public sealed class FilterOptions
{
    public List<string> Items { get; set; } = [];

    public List<string> Types { get; set; } = [];

    // Admits priority numbers up to and including this one (lower number = sooner); an item with no priority is not admitted.
    public double? PriorityAtMost { get; set; }

    internal IEnumerable<Violation> Validate(string path)
    {
        if (Items.Any(string.IsNullOrWhiteSpace))
        {
            yield return new(ViolationCode.Rejected, "Items must not contain a blank id.", $"{path}:Items");
        }

        if (Types.Any(string.IsNullOrWhiteSpace))
        {
            yield return new(ViolationCode.Rejected, "Types must not contain a blank type.", $"{path}:Types");
        }

        if (PriorityAtMost is { } p && double.IsNaN(p))
        {
            yield return new(ViolationCode.Rejected, "PriorityAtMost must be a number.", $"{path}:PriorityAtMost");
        }
    }
}

public sealed class RetryOptions
{
    public int Max { get; set; } = 2;
}

public sealed class HeartbeatOptions
{
    // Fraction of the lease length after which the lease is renewed.
    public double Fraction { get; set; } = 0.5;
}

public sealed class EscalationOptions
{
    public string Trigger { get; set; } = "ask";
}

public sealed class PromptOptions
{
    public string? Template { get; set; }

    // Path to a file holding the template, read once at validation. Not combinable with Template at the same level.
    public string? TemplateFile { get; set; }

    // User variables for `{name}` in the template; they overlay the built-ins and win on a name clash. Global level only.
    public Dictionary<string, string> Variables { get; set; } = [];
}

public sealed class StopOptions
{
    public string? File { get; set; }
}

public sealed class LogOptions
{
    public string? Path { get; set; }
}

public sealed record ResolvedAgent(string Name, AgentOptions Agent);
