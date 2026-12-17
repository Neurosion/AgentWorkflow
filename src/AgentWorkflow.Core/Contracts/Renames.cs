namespace AgentWorkflow.Core.Contracts;

// A name (setting, definition key, value or command) renamed in RenamedIn.
public sealed record Rename(string Old, string New, PackageVersion RenamedIn);

public enum RenameStatus
{
    // Still read, with a warning.
    Honoured,

    // No longer read.
    Retired,
}

public static class RenameWindow
{
    // Honoured while running Major.Minor equals RenamedIn Major.Minor (renamed 0.1.3: honoured at 0.1.5, retired at 0.2.0 and 1.1.3).
    public static RenameStatus Of(Rename rename, PackageVersion running)
    {
        ArgumentNullException.ThrowIfNull(rename);
        ArgumentNullException.ThrowIfNull(running);
        var status = running.SameMinor(rename.RenamedIn) ? RenameStatus.Honoured : RenameStatus.Retired;
        return status;
    }
}
