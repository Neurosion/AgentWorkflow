namespace AgentWorkflow.Application.Security;

// Where the signing key passphrase comes from. `prompt` (default) asks on the console; `env` and `file` are the explicit headless opt-in.
public sealed record PassphraseOptions(string From = PassphraseOptions.Prompt, string Env = PassphraseOptions.DefaultEnv, string? File = null)
{
    public const string Prompt = "prompt";
    public const string EnvSource = "env";
    public const string FileSource = "file";
    public const string DefaultEnv = "AW_SIGNING_PASSPHRASE";

    // The one warning text, shared by every command that resolves a passphrase headlessly and by setup's health check.
    public static string Warning(string source) =>
        $"unattended signing key passphrase source '{source}' is enabled; same-account agents may read it";

    // Null when valid; otherwise a message naming the setting under `section` (the settings section that holds the key paths).
    public string? Problem(string section)
    {
        var from = From?.Trim() ?? "";
        if (from is not (Prompt or EnvSource or FileSource)) return $"{section}:Passphrase:From must be prompt, env or file, not '{From}'.";
        if (from == FileSource && string.IsNullOrWhiteSpace(File)) return $"{section}:Passphrase:File is required when {section}:Passphrase:From is file.";
        if (from == EnvSource && string.IsNullOrWhiteSpace(Env)) return $"{section}:Passphrase:Env must name an environment variable.";
        return null;
    }
}
