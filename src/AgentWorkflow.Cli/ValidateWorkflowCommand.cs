using AgentWorkflow.Cli.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Cli;

// `validate-workflow --file <workflow.yaml> [--commands <catalog.yaml>] [--repo-root <abs path>] [--Store:Kind <kind>]`: loads the definition exactly as the server
// does and prints every violation with its YAML path. Needs no vault, token or env, so an agent can iterate on a
// draft in seconds. Without --commands (or Commands__Path) a workflow that names a command fails: the catalog is the allowlist.
// Commands using {repo}/{worktree} need --repo-root (or Worktree__RepoRoot), as on the server.
// --Store:Kind obsidian adds that store's layout warnings (`part-unhinted`).
// Output-schema lint hits print as "warning <code> <yaml path> (line, column): <message>" and do not fail validation.
// Exit 0 valid, 1 invalid or unreadable.
public static class ValidateWorkflowCommand
{
    public const string Usage = "validate-workflow --file <workflow.yaml> [--commands <catalog.yaml>] [--repo-root <abs path>] [--Store:Kind <kind>]";

    public static bool Matches(IReadOnlyList<string> args) => args is ["validate-workflow", ..];

    public static string[] Options(string[] args) => Matches(args) ? args[1..] : args;

    public static Task<int> RunAsync(Func<IHost> build, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            using var host = build();
            var file = host.Services.GetRequiredService<IConfiguration>()["file"];
            if (string.IsNullOrWhiteSpace(file))
            {
                stderr.WriteLine("validate-workflow requires --file <workflow.yaml>.");
                return Task.FromResult(1);
            }

            if (!File.Exists(file))
            {
                stderr.WriteLine($"validate-workflow: '{file}' not found.");
                return Task.FromResult(1);
            }

            var (violations, warnings) = ValidateHost.Validate(host, file);
            if (violations.Count == 0)
            {
                foreach (var line in warnings)
                {
                    stdout.WriteLine(line);
                }

                stdout.WriteLine($"OK {file}");
                return Task.FromResult(0);
            }

            foreach (var line in violations)
            {
                stderr.WriteLine(line);
            }

            stderr.WriteLine($"{violations.Count} violation(s) in {file}.");
            return Task.FromResult(1);
        }
        catch (Exception e)
        {
            stderr.WriteLine($"validate-workflow failed: {e.Message}");
            return Task.FromResult(1);
        }
    }
}
