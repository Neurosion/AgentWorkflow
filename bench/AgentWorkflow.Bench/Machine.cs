using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentWorkflow.Bench;

// The facts a table row depends on: before and after rows are comparable only on the same machine, OS build, runtime and commit.
public static class Machine
{
    public static string Describe(string repoRoot)
    {
        var text = new StringBuilder();
        text.AppendLine($"machine: {Environment.MachineName}");
        text.AppendLine($"cpus: {Environment.ProcessorCount}");
        text.AppendLine($"os: {RuntimeInformation.OSDescription}");
        text.AppendLine($"dotnet: {RuntimeInformation.FrameworkDescription}");
        text.AppendLine($"git-sha: {GitSha(repoRoot)}");
        return text.ToString();
    }

    private static string GitSha(string repoRoot)
    {
        try
        {
            var info = new ProcessStartInfo("git", ["-C", repoRoot, "rev-parse", "--short", "HEAD"]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(info);
            var sha = process!.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return sha.Length > 0 ? sha : "unknown";
        }
        catch (Exception)
        {
            return "unknown";
        }
    }
}
