using System.Text.RegularExpressions;
using AgentWorkflow.Application.Commands;

namespace AgentWorkflow.Infrastructure.Commands;

// Startup checks on one catalog entry. A problem here would otherwise surface as an unsafe or broken run.
public static partial class CommandSpecValidator
{
    // A shell would reinterpret argument text, which is what the input patterns exist to prevent.
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "dash", "fish", "csh", "tcsh", "ksh", "cmd", "powershell", "pwsh",
    };

    public static IReadOnlyList<string> Problems(CommandSpec spec)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(spec.Executable) || Shells.Contains(Path.GetFileNameWithoutExtension(spec.Executable)))
        {
            problems.Add("executable must be set and must not be a shell.");
        }

        if (spec.Timeout <= TimeSpan.Zero)
        {
            problems.Add("timeout must be positive.");
        }

        foreach (var (name, input) in spec.Inputs)
        {
            problems.AddRange(Input(name, input));
        }

        problems.AddRange(Placeholders(spec));
        problems.AddRange(Environment(spec.Env));
        return problems;
    }

    private static List<string> Input(string name, InputSpec input)
    {
        var problems = new List<string>();
        if (!Name().IsMatch(name) || TransitionCommands.BuiltIns.Contains(name))
        {
            problems.Add($"input '{name}' must be letters, digits, '_' or '-' and must not reuse a built-in variable name.");
        }

        Regex regex;
        try
        {
            regex = new($"^(?:{input.Pattern})$", RegexOptions.None, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            problems.Add($"input '{name}' pattern is invalid: {ex.Message}");
            return problems;
        }

        // A value starting with '-' would be read as an option by most tools.
        if (regex.IsMatch("-x") || regex.IsMatch("--x"))
        {
            problems.Add($"input '{name}' pattern allows a leading '-'; start it with (?!-).");
        }

        if (regex.IsMatch("") || regex.IsMatch("a\u0000b"))
        {
            problems.Add($"input '{name}' pattern allows an empty or NUL value.");
        }

        if (input.Default is { } d && !regex.IsMatch(d))
        {
            problems.Add($"input '{name}' default does not match its own pattern.");
        }

        return problems;
    }

    // Every {token} must be an input or built-in, and an input that may be unset only appears under a condition on it.
    private static IEnumerable<string> Placeholders(CommandSpec spec)
    {
        var known = spec.Inputs.Keys.Concat(TransitionCommands.BuiltIns).ToHashSet();
        var optional = spec.Inputs.Where(i => !i.Value.MustBeSupplied && i.Value.Default is null).Select(i => i.Key).ToHashSet();
        foreach (var arg in spec.Args)
        {
            if (arg.When is { } when && !spec.Inputs.ContainsKey(when.Input))
            {
                yield return $"condition names input '{when.Input}', which is not declared.";
            }

            var guarded = arg.When is { Negate: false, Input: var input } ? input : null;
            foreach (var used in arg.Templates.SelectMany(Tokens).Distinct())
            {
                if (!known.Contains(used))
                {
                    yield return $"'{{{used}}}' is neither an input nor a built-in variable.";
                }
                else if (optional.Contains(used) && used != guarded)
                {
                    yield return $"optional input '{used}' is used outside an `if` on it; make it required, give it a default, or guard the argument.";
                }
            }
        }

        if (spec.WorkingDirectory is { } cwd)
        {
            foreach (var used in Tokens(cwd).Distinct().Where(u => !known.Contains(u) || optional.Contains(u)))
            {
                yield return $"'{{{used}}}' in working-directory is not a built-in variable or always-set input.";
            }
        }
    }

    private static IEnumerable<string> Environment(IReadOnlyList<EnvVar> vars)
    {
        foreach (var v in vars)
        {
            if (string.IsNullOrWhiteSpace(v.Name) || v.Name.Contains('=', StringComparison.Ordinal) || v.Name.Contains('\0', StringComparison.Ordinal))
            {
                yield return $"env name '{v.Name}' is not a valid variable name.";
            }
            else if (v.Value?.Contains('\0', StringComparison.Ordinal) == true)
            {
                yield return $"env '{v.Name}' value contains NUL.";
            }
        }
    }

    private static IEnumerable<string> Tokens(string template) => Token().Matches(template).Select(m => m.Groups[1].Value);

    [GeneratedRegex(@"\{([A-Za-z][A-Za-z0-9._-]*)\}")]
    private static partial Regex Token();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]*$")]
    private static partial Regex Name();
}
