namespace AgentWorkflow.Tests.Mcp.Cli;

// A throwaway repo root (".git" dir, or file for a worktree) plus an outside folder for escape targets.
internal sealed class TempRepo : IDisposable
{
    private readonly DirectoryInfo _base = Directory.CreateTempSubdirectory("aw-scope-");

    public TempRepo(bool worktree = false)
    {
        Root = Dir("repo");
        Outside = Dir("outside");
        if (worktree)
        {
            File.WriteAllText(Path.Combine(Root, ".git"), "gitdir: /elsewhere/.git/worktrees/x\n");
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(Root, ".git"));
        }

        Directory.CreateDirectory(Path.Combine(Root, "src", "A"));
        File.WriteAllText(Path.Combine(Root, "src", "A", "x.cs"), "");
        File.WriteAllText(Path.Combine(Outside, "secret.cs"), "");
    }

    public string Base => _base.FullName;

    public string Root { get; }

    public string Outside { get; }

    public string In(params string[] parts) => Path.Combine([Root, .. parts]);

    // Skips only when the OS refuses link creation (TP-134).
    public void Link(string link, string target, bool directory)
    {
        try
        {
            if (directory)
            {
                Directory.CreateSymbolicLink(link, target);
            }
            else
            {
                File.CreateSymbolicLink(link, target);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Assert.Skip($"Symbolic links unavailable: {e.Message}");
        }
    }

    public void Dispose() => _base.Delete(recursive: true);

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_base.FullName, name)).FullName;
}
