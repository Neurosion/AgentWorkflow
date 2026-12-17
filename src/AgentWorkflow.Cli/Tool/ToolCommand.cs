using AgentWorkflow.Application.Security;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Cli.Tool;

// `tools` lists the tools; `call <tool> ...` or a verb (list, get, claim, submit, ...) runs one. Arguments bind from
// the tool's own input schema (see ArgumentBinder), so the command set follows the tools. Exit codes: see ExitCodes
// (0 ok, 1 refusal, 2 usage or configuration, 3 store failure); stdout stays empty on every non-zero exit.
public static class ToolCommand
{
    public const string Usage = """
        usage: tools
               call <tool> [--param value ...]
               <verb> [item] [--param value ...]      verbs: list, get, context, claim, submit, assign, create, workflow, summary
          --env-file <path> | AW_ENV_FILE   config, as in the MCP host entry; repeat --env-file to layer files, later ones override earlier ones
          --Identity:<Name> <value>   identity setting (Credential, Workflow, Role, Actor, Item); also Identity__<Name> env vars or lines in the env file
              Credential: a token to run as; a setting must equal the claim the token carries, and fills a claim it leaves open
              no Credential: a token is signed in process from the settings with your private key
          mint <role>[,<role>...] [--actor <n>] [--workflow <id>] [--format env]   sign tokens with your private key; env prints Identity__Credential=<token> for --env-file
          --param @file | @-   read the value from a file or stdin (e.g. submit ITEM --output @out.json)
        """;

    // Signs a token from claims with the operator's private key (server args carry --env-file and the Identity settings).
    public delegate string Mint(IReadOnlyList<string> serverArgs, TokenClaims claims);

    public static bool Matches(IReadOnlyList<string> args) =>
        args is ["tools" or "call" or "mint", ..] || (args is [var verb, ..] && ToolVerbs.Aliases.ContainsKey(verb));

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        Func<IReadOnlyList<string>, CancellationToken, Task<IToolRunner>> connect,
        Func<string, string?> env,
        Mint mint,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        string Read(string path)
        {
            if (path != "-")
            {
                return File.ReadAllText(path);
            }

            try
            {
                return stdin.ReadToEnd();
            }
            catch (System.Text.DecoderFallbackException)
            {
                throw new FormatException("stdin is not valid UTF-8.");
            }
        }

        var (rest, serverArgs) = Globals(args, env("AW_ENV_FILE"));
        if (rest is ["mint", ..])
        {
            return RunMint(rest, serverArgs, mint, stdout, stderr);
        }

        if (rest is ["call"])
        {
            stderr.WriteLine(Usage);
            return ExitCodes.Usage;
        }

        IToolRunner opened;
        try
        {
            opened = await connect(serverArgs, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            stderr.WriteLine($"{(rest.Count > 0 ? rest[0] : "tool")} failed: {e.Message}");
            return ExitCodes.For(e, starting: true);
        }

        try
        {
            await using var client = opened;
            var tools = await client.ListAsync(ct);
            if (rest is ["tools", ..])
            {
                List(tools, stdout);
                return 0;
            }

            var (requested, toolArgs) = rest is ["call", var called, ..]
                ? (called, rest.Skip(2).ToList())
                : (ToolVerbs.Aliases[rest[0]], rest.Skip(1).ToList());
            var spec = tools.FirstOrDefault(t => t.Name == requested.Replace('-', '_'));
            if (spec is null)
            {
                stderr.WriteLine($"unknown tool '{requested}'. Available: {string.Join(", ", tools.Select(t => t.Name))}");
                return ExitCodes.Usage;
            }

            var bound = ArgumentBinder.Bind(spec.InputSchema, toolArgs, Read);
            if (bound.Arguments is not { } arguments)
            {
                stderr.WriteLine($"{spec.Name}: {bound.Error}");
                return ExitCodes.Usage;
            }

            // Only an argument-mode server lists the token argument; connection mode takes the identity from the options.
            if (client.Identity.Credential is { } token && ArgumentBinder.HasParameter(spec.InputSchema, ToolArguments.TokenKey))
            {
                arguments[ToolArguments.TokenKey] = token;
            }

            var reply = await client.CallAsync(spec.Name, arguments, ct);
            (reply.IsError ? stderr : stdout).WriteLine(reply.Text);
            return ExitCodes.For(reply);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            stderr.WriteLine($"{(rest.Count > 0 ? rest[0] : "tool")} failed: {e.Message}");
            return ExitCodes.For(e, starting: false);
        }
    }

    // `mint <role>[,<role>...]`: one role prints the bare token, several print role -> token JSON; `--format env` prints Identity__Credential=<token> for --env-file.
    private static int RunMint(List<string> words, IReadOnlyList<string> serverArgs, Mint mint, TextWriter stdout, TextWriter stderr)
    {
        string? format = null;
        var positional = new List<string>();
        var identityArgs = new List<string>(serverArgs);
        for (var i = 1; i < words.Count; i++)
        {
            switch (words[i])
            {
                case "--format" when i + 1 < words.Count:
                    format = words[++i];
                    break;
                case "--actor" when i + 1 < words.Count:
                    identityArgs.AddRange([$"--{IdentityOptions.Section}:{nameof(IdentityOptions.Actor)}", words[++i]]);
                    break;
                case "--workflow" when i + 1 < words.Count:
                    identityArgs.AddRange([$"--{IdentityOptions.Section}:{nameof(IdentityOptions.Workflow)}", words[++i]]);
                    break;
                default:
                    positional.Add(words[i]);
                    break;
            }
        }

        var roles = positional.SelectMany(w => w.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct().ToList();
        if (roles.Count == 0)
        {
            stderr.WriteLine("usage: mint <role>[,<role>...] [--actor <name>] [--workflow <id>] [--format env] [--env-file <path>]");
            return ExitCodes.Usage;
        }

        if (format is not (null or "env"))
        {
            stderr.WriteLine($"mint: unknown --format '{format}' (env).");
            return ExitCodes.Usage;
        }

        if (format == "env" && roles.Count > 1)
        {
            stderr.WriteLine("mint: --format env takes one role.");
            return ExitCodes.Usage;
        }

        try
        {
            var settings = CliIdentity.Settings(identityArgs);
            var who = string.IsNullOrWhiteSpace(settings.Actor) ? CliIdentity.UserName : settings.Actor;
            var minted = roles.ToDictionary(
                r => r,
                r => mint(identityArgs, CliIdentity.ClaimsOf(new IdentityOptions { Workflow = settings.Workflow, Role = r, Actor = $"{who}-{r}" })));
            if (format == "env")
            {
                stdout.WriteLine($"{IdentityOptions.Section}__{nameof(IdentityOptions.Credential)}={minted[roles[0]]}");
            }
            else
            {
                stdout.WriteLine(roles.Count == 1 ? minted[roles[0]] : System.Text.Json.JsonSerializer.Serialize(minted));
            }

            return 0;
        }
        catch (Exception e)
        {
            stderr.WriteLine($"mint failed: {e.Message}");
            return ExitCodes.Usage;
        }
    }

    private static void List(IReadOnlyList<ToolSpec> tools, TextWriter stdout)
    {
        foreach (var tool in tools)
        {
            stdout.WriteLine($"{tool.Name}  {tool.Description.Split('.')[0]}.");
            foreach (var (name, type, required, description) in ArgumentBinder.Describe(tool.InputSchema))
            {
                stdout.WriteLine($"    --{name} <{type}>{(required ? " (required)" : "")}  {description}");
            }
        }
    }

    // --env-file (repeatable; AW_ENV_FILE is the lowest layer) and the --Identity:<Name> settings go to the host's configuration; everything else is the verb's own arguments.
    private static (List<string> Words, List<string> ServerArgs) Globals(IReadOnlyList<string> args, string? envFileFromEnv)
    {
        var envFiles = new List<string>();
        if (!string.IsNullOrWhiteSpace(envFileFromEnv))
        {
            envFiles.Add(envFileFromEnv);
        }

        var identityArgs = new List<string>();
        var rest = new List<string>();
        var prefix = $"--{IdentityOptions.Section}:";
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--env-file" && i + 1 < args.Count)
            {
                envFiles.Add(args[++i]);
            }
            else if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && args[i].Contains('='))
            {
                identityArgs.Add(args[i]);
            }
            else if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                identityArgs.AddRange([args[i], args[++i]]);
            }
            else
            {
                rest.Add(args[i]);
            }
        }

        // Indexed keys bind as a list, which HostBuilders.AddEnvFile layers in order.
        return (rest, [.. envFiles.SelectMany((f, i) => new[] { $"--{HostBuilders.EnvFileKey}:{i}", f }), .. identityArgs]);
    }
}
