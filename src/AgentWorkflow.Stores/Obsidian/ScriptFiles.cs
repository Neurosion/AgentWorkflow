namespace AgentWorkflow.Stores.Obsidian;

// Scratch files for ObsidianCliRunner (a long script handed to Obsidian by path; the opt-in trace of every script). Never a store write:
// the note store stays the vault. Each file is written temp+rename so a reader never sees half a script.
internal static class ScriptFiles
{
    // Writes `text` (UTF-8, no BOM) to <dir>/<name>, creating dir. Returns the full path.
    public static async Task<string> Write(string dir, string name, string text)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var target = Path.Combine(dir, name);
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, text, CancellationToken.None);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            Delete(temp);
            throw;
        }

        return target;
    }

    // Deletes files in `dir` matching `pattern` last written more than `olderThan` ago: leftovers of a crashed or killed run. Never fails.
    public static void Sweep(string dir, string pattern, TimeSpan olderThan)
    {
        try
        {
            var cutoff = DateTime.UtcNow - olderThan;
            foreach (var file in Directory.EnumerateFiles(dir, pattern))
                if (File.GetLastWriteTimeUtc(file) < cutoff) Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
