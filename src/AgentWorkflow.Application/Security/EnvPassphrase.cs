using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Security;

// The passphrase from a named environment variable, read once per instance. Opt-in only (PassphraseSources).
public sealed class EnvPassphrase(string variable, Func<string, string?>? getEnvironmentVariable = null) : IPassphraseSource
{
    private readonly Func<string, string?> _get = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    private string? _value;
    private bool _read;

    public Outcome<char[]> Read(string prompt)
    {
        if (!_read)
        {
            _value = _get(variable);
            _read = true;
        }

        return string.IsNullOrEmpty(_value)
            ? Outcome<char[]>.Fail("passphrase-missing", $"Environment variable {variable} is not set or is empty; it holds the signing key passphrase.")
            : Outcome.Ok(_value.ToCharArray());
    }
}
