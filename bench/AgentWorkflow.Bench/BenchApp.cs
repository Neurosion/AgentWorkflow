namespace AgentWorkflow.Bench;

// Entry point shared by Program and by tests that run the bench in process.
public static class BenchApp
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length > 0 && args[0] == ChildArgs.Verb) return await ChildWorker.RunAsync(ChildArgs.Parse(args));

        var repoRoot = FindRepoRoot();
        var defaultWorkflow = Path.Combine(repoRoot, "tests", "AgentWorkflow.Tests", "Fixtures", "server-engine.yaml");
        var options = BenchOptions.Parse(args, defaultWorkflow);
        if (options is null)
        {
            Console.Error.WriteLine(BenchOptions.Usage);
            return 2;
        }

        return await BenchRunner.RunAsync(options, repoRoot);
    }

    // Walks up from the working directory, then from the binary, to the folder holding AgentWorkflow.slnx.
    private static string FindRepoRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "AgentWorkflow.slnx"))) return dir.FullName;
        }

        throw new InvalidOperationException("AgentWorkflow.slnx not found above the working directory or the binary.");
    }
}
