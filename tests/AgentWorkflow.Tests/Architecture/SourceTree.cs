namespace AgentWorkflow.Tests.Architecture;

internal static class SourceTree
{
    public const string SolutionFile = "AgentWorkflow.slnx";

    public static string Root { get; } = FindRoot();

    public static string ProjectDir(string project) => Path.Combine(Root, "src", project);

    public static IEnumerable<string> CSharpFiles(string project) =>
        Directory.EnumerateFiles(ProjectDir(project), "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(Path.GetRelativePath(ProjectDir(project), f)));

    // Files git would commit: tracked plus untracked-not-ignored, so machine-local ignored files (aw setup output, env files) never count.
    public static IReadOnlyList<string> CommittableFiles()
    {
        var info = new System.Diagnostics.ProcessStartInfo("git", "ls-files -z --cached --others --exclude-standard") { WorkingDirectory = Root, RedirectStandardOutput = true, UseShellExecute = false };
        using var git = System.Diagnostics.Process.Start(info) ?? throw new InvalidOperationException("git did not start.");
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        if (git.ExitCode != 0) throw new InvalidOperationException($"git ls-files exited {git.ExitCode}.");
        return [.. output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(f => Path.Combine(Root, f)).Where(File.Exists)];
    }

    private static bool IsBuildOutput(string relative) =>
        relative.Split(Path.DirectorySeparatorChar).FirstOrDefault() is "bin" or "obj";

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, SolutionFile)))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException($"{SolutionFile} not found above {AppContext.BaseDirectory}.");
    }
}
