using System.Text.Json;
using AgentWorkflow.Cli.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Cli;

// `mint-token --workflow id --role r --actor a`: one actor, one token, minted once at setup time (not
// re-issued per call - see SignedTokenValidator). Prints the token to stdout so it can be pasted into whatever
// carries the agent's per-call tool arguments (e.g. its own instructions file).
// `--roles a,b,c` mints one token per role and prints a JSON object role -> token, so an orchestrator can hand each
// subagent only its own; each token's actor is `<actor>-<role>` (or the role when no actor is given), so leases
// never collide across roles. Any role may be minted: the CLI needs the signing key, which an agent must never hold.
public static class MintTokenCommand
{
    public static bool Matches(IReadOnlyList<string> args) => args is ["mint-token", ..];

    public static bool IsHelp(IReadOnlyList<string> args) => args.Skip(1).Any(a => a is "--help" or "-h" or "-?" or "help");

    public const string Usage = """
        usage: mint-token --workflow <id> [--role <role> [--item <id>]] [--actor <actor>] [--env-file <path>] [--private-key <path> | --keys-dir <dir>]
               mint-token --workflow <id> --roles <a,b,c> [--actor <prefix>] [--env-file <path>] [--private-key <path> | --keys-dir <dir>]
          --workflow  id of a registered workflow (Workflows:<id>:Path)
          --role      one role; prints the token
          --roles     comma list; prints JSON role -> token, each actor <actor>-<role>
          --actor     lease identity; defaults to the role
          --item      work item the token is for; needs --role (not --roles); carried, not yet enforced
          --private-key  es256 private key file; default: next to the public key in --env-file (error if missing), else, with no public key, <keys-dir>/<workflow>.private.pem
          --keys-dir  directory of key files (default ~/.agentworkflow/keys)
          --env-file  KEY=VALUE file read for the settings below (setup writes .agentworkflow/local.env); overrides real env vars for every key it defines; command-line options still win
        The private key is passphrase-encrypted: mint-token asks for the passphrase on the console (no echo). Without a console it refuses; for CI set Session__Passphrase__From to env or file (opt-in; a warning is printed).
        env: Session__PrivateKeyPath (optional override of the private key file; the server never holds it)
             Session__Passphrase__From (prompt, env or file; default prompt), Session__Passphrase__Env (variable name, default AW_SIGNING_PASSPHRASE), Session__Passphrase__File (owner-only file, first line)
             Session__Lifetime (token lifetime, default 1.00:00:00 = one day; e.g. 08:00:00)
        """;

    public static string[] Options(string[] args) => Matches(args) ? args[1..] : args;

    public static Task<int> RunAsync(Func<IHost> build, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            using var host = build();
            var config = host.Services.GetRequiredService<IConfiguration>();
            var workflowId = config["workflow"];
            var role = config["role"];
            var actor = config["actor"];
            var item = config["item"];
            if (string.IsNullOrWhiteSpace(workflowId))
            {
                stderr.WriteLine("mint-token requires --workflow <id>.");
                stderr.WriteLine(Usage);
                return Task.FromResult(1);
            }

            if (item is not null && (config["roles"] is { Length: > 0 } || string.IsNullOrWhiteSpace(role)))
            {
                stderr.WriteLine("mint-token: --item names one item, so it needs --role, not --roles.");
                stderr.WriteLine(Usage);
                return Task.FromResult(1);
            }

            if (config["roles"] is { Length: > 0 } roles)
            {

                var minted = roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct()
                    .ToDictionary(r => r, r => MintTokenHost.Mint(host, workflowId, r, actor is null ? r : $"{actor}-{r}"));
                stdout.WriteLine(JsonSerializer.Serialize(minted));
                return Task.FromResult(0);
            }

            stdout.WriteLine(MintTokenHost.Mint(host, workflowId, role, actor, item));
            return Task.FromResult(0);
        }
        catch (Exception e)
        {
            stderr.WriteLine($"mint-token failed: {e.Message}");
            return Task.FromResult(1);
        }
    }
}
