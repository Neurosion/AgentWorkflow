using System.Diagnostics;
using System.Security.Cryptography;

namespace AgentWorkflow.Tests.Samples.WorkflowPages;

/// <summary>One test's folder under <c>artifacts/</c> (gitignored) with fixture samples, output folders and a runner for scripts/build-workflow-pages.ps1.</summary>
public sealed class PagesHarness : IDisposable
{
    public static readonly string RepoRoot = FindRepoRoot();

    public static readonly string Staging = Path.Combine(RepoRoot, "artifacts", "workflow-pages.staging");

    private static readonly string FixtureRoot = Path.Combine(RepoRoot, "tests", "AgentWorkflow.Tests", "Samples", "WorkflowPages");

    public static readonly string Dll = Path.Combine(AppContext.BaseDirectory, "AgentWorkflow.Cli.dll");

    public string Root { get; } = Path.Combine(RepoRoot, "artifacts", "wfp-" + Guid.NewGuid().ToString("N"));

    public string Samples => Path.Combine(Root, "samples");

    public string Pages => Path.Combine(Root, "pages");

    public string Site => Path.Combine(Root, "site");

    public PagesHarness() => CopyFixtures(Path.Combine(FixtureRoot, "samples"), Samples);

    public void Dispose()
    {
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }

    public static string StubScript => Path.Combine(FixtureRoot, "stub-aw.ps1");

    public static string ExtraFixture(string name) => Path.Combine(FixtureRoot, "extra", name);

    public static string Script => Path.Combine(RepoRoot, "scripts", "build-workflow-pages.ps1");

    public void AddSample(string relative, string fromExtra)
    {
        var target = Path.Combine(Samples, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(ExtraFixture(fromExtra), target, overwrite: true);
    }

    public string SamplePath(string relative) => Path.Combine(Samples, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Runs the script with the real CLI, or with <paramref name="aw"/> (comma list) when given.</summary>
    public Result Run(string? aw = null, IReadOnlyDictionary<string, string>? environment = null, bool omitAw = false, string? samples = null, string? siteUrl = null, string? viewer = null)
    {
        var psi = new ProcessStartInfo("pwsh") { WorkingDirectory = RepoRoot, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in (string[])["-NoProfile", "-NonInteractive", "-File", Script, "-Samples", samples ?? Samples, "-PagesOut", Pages, "-SiteOut", Site]) psi.ArgumentList.Add(a);
        if (!omitAw)
        {
            psi.ArgumentList.Add("-Aw");
            psi.ArgumentList.Add(aw ?? "dotnet," + Dll);
        }
        if (siteUrl is not null)
        {
            psi.ArgumentList.Add("-SiteUrl");
            psi.ArgumentList.Add(siteUrl);
        }
        if (viewer is not null)
        {
            psi.ArgumentList.Add("-Viewer");
            psi.ArgumentList.Add(viewer);
        }
        psi.Environment.Remove("AW");
        foreach (var (key, value) in environment ?? new Dictionary<string, string>()) psi.Environment[key] = value;
        using var p = Process.Start(psi)!;
        var outputTask = p.StandardOutput.ReadToEndAsync();
        var errorTask = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return new Result(p.ExitCode, outputTask.Result, errorTask.Result);
    }

    /// <summary>Stub aw: the real CLI, but exit 1 for <paramref name="verb"/> on files ending in <paramref name="file"/>.</summary>
    public static string Stub(string verb, string file) =>
        $"pwsh,-NoProfile,-File,{StubScript},-Dll,{Dll},-FailVerb,{verb},-FailFile,{file}";

    /// <summary>Relative path (forward slashes) to SHA-256 of every file under <paramref name="folder"/>; empty when it does not exist.</summary>
    public static SortedDictionary<string, string> Hashes(string folder)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(folder)) return map;
        foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            map[Path.GetRelativePath(folder, f).Replace('\\', '/')] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)));
        return map;
    }

    public static string ErrorLine(Result result, string needle) =>
        result.Err.Split('\n').FirstOrDefault(l => l.StartsWith("build-workflow-pages: ", StringComparison.Ordinal) && l.Contains(needle, StringComparison.Ordinal))
        ?? throw new Xunit.Sdk.XunitException($"no 'build-workflow-pages: ' stderr line containing '{needle}'. stderr was: {result.Err}");

    public sealed record Result(int Exit, string Out, string Err)
    {
        public string Both => Out + Err;
    }

    private static void CopyFixtures(string from, string to)
    {
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target);
        }
    }

    private static string FindRepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "scripts", "build-workflow-pages.ps1"))) return d.FullName;
        throw new DirectoryNotFoundException("scripts/build-workflow-pages.ps1 not found above the test binary");
    }
}
