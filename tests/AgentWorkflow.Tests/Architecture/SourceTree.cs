namespace AgentWorkflow.Tests.Architecture;

internal static class SourceTree
{
    public const string SolutionFile = "AgentWorkflow.slnx";

    public static string Root { get; } = FindRoot();

    public static string ProjectDir(string project) => Path.Combine(Root, "src", project);

    public static IEnumerable<string> CSharpFiles(string project) =>
        Directory.EnumerateFiles(ProjectDir(project), "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(Path.GetRelativePath(ProjectDir(project), f)));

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
