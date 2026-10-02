using System.Diagnostics;
using AgentWorkflow.Application.Worktrees;
using AgentWorkflow.Domain.Primitives;

namespace AgentWorkflow.Infrastructure.Worktrees;

// Argument list, never a shell string: branch and path derive from an item id.
public sealed class GitWorktreeGateway : IWorktreeGateway
{
    public async Task<Outcome<WorktreeState>> EnsureAsync(string repoRoot, string branch, string relativePath, CancellationToken ct)
    {
        var path = Path.GetFullPath(Path.Combine(repoRoot, relativePath));
        var listed = await GitAsync(repoRoot, ["worktree", "list", "--porcelain"], ct);
        if (listed.Code != 0)
        {
            return Fail(listed);
        }

        if (Registered(listed.Output, path))
        {
            return Outcome.Ok(new WorktreeState(path, false));
        }

        var exists = (await GitAsync(repoRoot, ["show-ref", "--verify", "--quiet", $"refs/heads/{branch}"], ct)).Code == 0;
        var added = await GitAsync(repoRoot, exists ? ["worktree", "add", path, branch] : ["worktree", "add", path, "-b", branch], ct);
        return added.Code == 0 ? Outcome.Ok(new WorktreeState(path, true)) : Fail(added);
    }

    private static bool Registered(string porcelain, string path) =>
        porcelain.Split('\n').Any(l => l.StartsWith("worktree ", StringComparison.Ordinal)
            && string.Equals(Path.GetFullPath(l["worktree ".Length..].Trim()), path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    private static Outcome<WorktreeState> Fail((int Code, string Output, string Error) result) =>
        Outcome.Fail<WorktreeState>(new Violation(ViolationCode.Rejected, $"git failed ({result.Code}): {result.Error.Trim()}", null));

    private static async Task<(int Code, string Output, string Error)> GitAsync(string repoRoot, string[] args, CancellationToken ct)
    {
        var info = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("-C");
        info.ArgumentList.Add(repoRoot);
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("git did not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await error);
    }
}
