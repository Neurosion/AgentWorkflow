namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

public interface ITempNoteStore
{
    // Entry names directly in TempFolder; a missing folder is empty.
    Task<IReadOnlyList<string>> ListTempNotesAsync(CancellationToken ct);

    // Already gone (404) is success.
    Task DeleteTempNoteAsync(TempNoteName name, CancellationToken ct);
}
