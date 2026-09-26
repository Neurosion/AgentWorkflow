namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

public sealed class ObsidianOptions
{
    public Uri BaseAddress { get; set; } = new("https://127.0.0.1:27124/");

    public string ApiKey { get; set; } = "";

    // Vault-relative, '/'-separated; empty = vault root.
    public string NotesFolder { get; set; } = "";

    // Vault-relative staging folder for create (POST here, then MOVE into NotesFolder).
    public string TempFolder { get; set; } = ".agentworkflow/tmp";

    // Must outlast a create's POST→MOVE window, or a sweep can delete a temp note mid-create.
    public TimeSpan TempNoteMaxAge { get; set; } = TimeSpan.FromHours(1);

    public TimeSpan TempSweepInterval { get; set; } = TimeSpan.FromHours(1);

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    // SHA-256 hex of the plugin's self-signed leaf cert; null = normal chain validation only.
    public string? CertificateThumbprint { get; set; }
}
