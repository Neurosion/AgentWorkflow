namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

public sealed class ObsidianOptions
{
    public Uri BaseAddress { get; set; } = new("https://127.0.0.1:27124/");

    public string ApiKey { get; set; } = "";

    // Vault-relative, '/'-separated; empty = vault root.
    public string NotesFolder { get; set; } = "";

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
}
