using AgentWorkflow.Cli.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Hooks;

namespace AgentWorkflow.Cli;

// `hook pre-tool-use --role r --actor a [--workflow-id w]`: one check per process, no MCP transport, so no per-call token to decode
// either — CLI args are still this path's only identity source (unlike MCP calls, where ToolCalls own it).
public static class HookCommand
{
    private const string DefaultWorkflowId = "default";

    public const string Usage = """
        usage: hook pre-tool-use --role <role> --actor <actor> [--workflow-id <id>] [--env-file <path>]
               hook post-tool-use [--threshold <n>] [--state-dir <dir>]
          pre-tool-use   reads a PreToolUse JSON document on stdin; exit 2 blocks the edit (no live lease on a file-scoped item,
                      several, or a path outside the scope or repo), any failure blocks; exit 0 allows. Checks tool_input.file_path and
                      tool_input.notebook_path; an input naming both checks both
          --role, --actor  identity of the editing session (no token: this is a per-process check); a blank value blocks the edit, naming AGENT_ROLE or AGENT_ACTOR
          --workflow-id  registered workflow to check against (default "default")
          --env-file  KEY=VALUE file with the server settings, as for the server
          pre-tool-use never prints this usage: a help word after it is checked like any argument; use `hook --help`
          post-tool-use  reads a PostToolUse JSON document on stdin; the n-th run of the same shell command in a session exits 2 with a nudge; advisory, any failure exits 0
          --threshold  n-th run that nudges (default 3, at least 2)
          --state-dir  where per-session counts are kept (default <temp>/agentworkflow-hook)
        Only exit 2 blocks or nudges in Claude Code; keep the client's hook timeout above Hook:Timeout.
        """;

    public static bool Matches(IReadOnlyList<string> args) => args is ["hook", "pre-tool-use", ..];

    // A bare hook verb or a help flag prints the usage, never after pre-tool-use: usage exits 0, which allows the edit,
    // and a help word there can be an option value.
    public static bool IsHelp(IReadOnlyList<string> args) =>
        args is ["hook", ..] && !Matches(args) && (args.Count == 1 || args.Skip(1).Any(a => a is "--help" or "-h" or "-?" or "help"));

    public static string[] Options(string[] args) => Matches(args) ? args[2..] : args;

    /// <summary>The block message when the role or actor is blank (an unset <c>AGENT_ROLE</c>/<c>AGENT_ACTOR</c> expands to nothing), else null.</summary>
    internal static string? MissingIdentity(string? role, string? actor)
    {
        List<string> missing = [];
        if (string.IsNullOrWhiteSpace(role))
        {
            missing.Add($"no role given (--role is empty; set {ScopeHook.RoleVariable} in the agent's environment)");
        }

        if (string.IsNullOrWhiteSpace(actor))
        {
            missing.Add($"no actor given (--actor is empty; set {ScopeHook.ActorVariable} in the agent's environment)");
        }

        return missing.Count == 0 ? null : $"File scope blocked the edit: {string.Join("; ", missing)}";
    }

    // Startup (definition, role, options) runs inside the same fail-closed net as the check itself.
    public static async Task<int> RunAsync(Func<IHost> build, TextReader stdin, TextWriter stderr, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            using var host = build();
            await host.StartAsync(ct);
            try
            {
                using var scope = host.Services.CreateScope();
                var session = scope.ServiceProvider.GetRequiredService<IOptions<SessionOptions>>().Value;
                if (MissingIdentity(session.Role, session.Actor) is { } missing)
                {
                    await stderr.WriteLineAsync(missing);
                    return PreToolUseHook.Block;
                }

                scope.ServiceProvider.GetRequiredService<RequestContextHolder>().Value =
                    new RequestContext(session.WorkflowId ?? DefaultWorkflowId, session.Role, session.Actor);
                return await scope.ServiceProvider.GetRequiredService<PreToolUseHook>().RunAsync(stdin, stderr, ct);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        }
        catch (Exception e)
        {
            await stderr.WriteLineAsync($"File scope blocked the edit (fail closed): {e.Message}");
            return PreToolUseHook.Block;
        }
    }
}
