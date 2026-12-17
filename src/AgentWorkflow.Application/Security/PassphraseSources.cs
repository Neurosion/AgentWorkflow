using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Security;

// Chooses the passphrase source. Only the configured source is ever touched: with `prompt` the variable and file are never read.
public static class PassphraseSources
{
    public const string NoConsole = "no-console";

    public static Outcome<IPassphraseSource> From(PassphraseOptions options, IPassphraseSource console, Action<string> warn, string section = "Token", Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(warn);
        var problem = options.Problem(section);
        if (problem is not null) return Outcome<IPassphraseSource>.Fail("invalid-option", problem);

        IPassphraseSource source = options.From.Trim() switch
        {
            PassphraseOptions.EnvSource => new Warned(new EnvPassphrase(options.Env, getEnvironmentVariable), PassphraseOptions.EnvSource, warn),
            PassphraseOptions.FileSource => new Warned(new FilePassphrase(options.File!), PassphraseOptions.FileSource, warn),
            _ => new Prompted(console, section),
        };
        return Outcome.Ok(source);
    }

    // The warning is written once per resolve, before the passphrase is read.
    private sealed class Warned(IPassphraseSource inner, string kind, Action<string> warn) : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt)
        {
            warn(PassphraseOptions.Warning(kind));
            return inner.Read(prompt);
        }
    }

    // A console that has no terminal names the opt-in setting.
    private sealed class Prompted(IPassphraseSource console, string section) : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt)
        {
            var result = console.Read(prompt);
            return !result.IsOk && result.Violation!.Code == NoConsole
                ? Outcome<char[]>.Fail(NoConsole, $"no console for the signing key passphrase; set {section}:Passphrase:From to env or file for headless use")
                : result;
        }
    }
}
