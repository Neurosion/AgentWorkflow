using AgentWorkflow.Application.Commands;

namespace AgentWorkflow.Infrastructure.Commands;

// What this server can offer a command: executables on disk, variables it holds, a repo root for {repo}/{worktree}.
public sealed record CommandHost(Func<string, string?> Variable, Func<string, bool> HasExecutable, bool HasRepo)
{
    public static CommandHost Process(bool hasRepo) => new(Environment.GetEnvironmentVariable, ExecutableLocator.Exists, hasRepo);

    public IReadOnlyList<string> Missing(CommandSpec spec)
    {
        var missing = new List<string>();
        if (!HasExecutable(spec.Executable))
        {
            missing.Add($"executable '{spec.Executable}' not found");
        }

        missing.AddRange(spec.Env.Where(e => e.From is { } from && Variable(from) is null).Select(e => $"server variable '{e.From}' (for env {e.Name}) is not set"));

        var templates = spec.Args.SelectMany(a => a.Templates).Append(spec.WorkingDirectory ?? "");
        if (!HasRepo && templates.Any(t => t.Contains("{repo}", StringComparison.Ordinal) || t.Contains("{worktree}", StringComparison.Ordinal)))
        {
            missing.Add("Worktree:RepoRoot is not configured");
        }

        return missing;
    }
}
