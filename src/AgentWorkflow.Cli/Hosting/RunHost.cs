using System.Security.Cryptography;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Orchestration.Prompt;
using AgentWorkflow.Cli.Orchestration.Scheduler;
using AgentWorkflow.Application.Worktrees;
using AgentWorkflow.Cli.Agents.Acp.Adapter;
using AgentWorkflow.Cli.Agents.Cli;
using AgentWorkflow.Cli.Agents.Run;
using AgentWorkflow.Cli.Agents.Sessions;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Cli;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Cli.Hosting;

// Composition for `run`: the server's store and workflow registry (never started, no transport) plus the launcher's
// ports. Stores stays behind this boundary (CompositionRootTests).
//
// Usage caps differ by agent kind, because the agents report differently: a cli agent's tokens are input + output +
// cache-creation (cache reads are not counted) and its turns are counted from the stream; an acp agent reports the
// context in use and no turns, so Limits:MaxTurns is only enforced for cli agents.
public static class RunHost
{
    public const string WorkflowKey = "workflow";
    public const string DefaultLogPath = ".agentworkflow/run/runs.jsonl";

    // What an agent may inherit from the launcher. Extend with Run:Env:Allow:<n>; names that carry signing material or identity are refused by the session factory.
    private static readonly string[] DefaultEnvAllowlist =
    [
        "PATH", "PATHEXT", "SystemRoot", "SYSTEMROOT", "ComSpec", "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH",
        "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "TMPDIR", "LANG", "DOTNET_ROOT",
    ];

    // Config the agent's own server needs to see the same workflow and store. Secrets are not copied: they travel only through --env-file.
    private static readonly string[] ForwardedSections = [.. new[] { "Workflows:", "Engine:", "Commands:", "Worktree:", "Reporting:", "Server:" }.Concat(StoreModules.ForwardedPrefixes)];
    private static readonly string[] SecretNames = ["ApiKey", "Secret", "Private", "Token", "Password", "Credential", "Passphrase"];

    public static HostApplicationBuilder CreateBuilder(string[] args, TextWriter? report = null)
    {
        var builder = HostBuilders.Create(args);
        builder.Logging.ClearProviders();
        builder.AddAgentWorkflowServices(TelemetryNames.Hosts.Run);
        builder.Services.AddRun(builder.Configuration, report ?? TextWriter.Null);
        return builder;
    }

    public static IServiceCollection AddRun(this IServiceCollection services, IConfiguration config, TextWriter report)
    {
        var workflowId = WorkflowIdOf(config);
        var options = config.GetSection(RunOptions.Section).Get<RunOptions>() ?? new RunOptions();

        // The passphrase is resolved once, a root-signed grant is minted and the root key dropped; each agent token only narrows the grant.
        services.TryAddSingleton(TimeProvider.System);
        MintTokenHost.AddPassphrase(services, config);

        services.AddSingleton(options);
        services.AddSingleton<IRunReport>(new LockedReport(report));
        services.AddSingleton(sp => new EngineRunSessions(sp.GetRequiredService<EngineWorld>(), options));
        services.AddSingleton<IRunWork>(sp => new EngineRunWork(
            sp.GetRequiredService<EngineWorld>(), sp.GetRequiredService<EngineRunSessions>(), options, sp.GetRequiredService<IRunReport>()));
        services.AddSingleton<IAgentCredentials>(sp => new DelegatedRunCredentials(
            OpenGrant(config, workflowId, sp.GetRequiredService<EngineWorld>().Access.AgentRoles, sp.GetRequiredService<IPassphraseSource>(), sp.GetRequiredService<TimeProvider>()),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IRunLog>(sp => new LaunchTelemetryRunLog(new JsonlRunLog(options.Log.Path ?? DefaultLogPath), sp.GetRequiredService<OtelCallLog>(), workflowId));
        services.AddSingleton<IStopSignal>(new FileStopSignal(options.Stop.File));
        services.AddSingleton<IStreamingCommandRunner, StreamingProcessRunner>();
        services.AddSingleton(sp => new AgentSessionFactory(SessionOptions(config), Environment.GetEnvironmentVariable));
        foreach (var kind in AgentKinds.Known)
        {
            services.AddSingleton<IAgentAdapter>(sp => new AgentRouter(
                kind, options, sp.GetRequiredService<IRunWork>(), sp.GetRequiredService<EngineRunSessions>(),
                Layout(sp.GetRequiredService<IOptions<WorktreeOptions>>().Value),
                (k, agent) => CreateAdapter(sp, k, agent, TranscriptDirectory(options))));
        }

        services.AddSingleton(sp => new RunScheduler(
            options, sp.GetRequiredService<IRunWork>(), sp.GetRequiredService<IAgentCredentials>(),
            sp.GetServices<IAgentAdapter>(), sp.GetRequiredService<IRunLog>(), sp.GetRequiredService<IStopSignal>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IRunReport>()));
        services.AddSingleton<IRunRoster>(sp => new Roster(sp, options));
        return services;
    }

    // How long the run grant lives; an agent token is cut to it, so a run longer than this stops issuing credentials.
    public static readonly TimeSpan GrantLifetime = TimeSpan.FromHours(24);

    // Opens the encrypted signing key once, signs the run grant and drops the root key. Throws with a message free of key and passphrase text.
    internal static RunGrant OpenGrant(IConfiguration config, string workflowId, IReadOnlySet<string> roles, IPassphraseSource passphrase, TimeProvider time)
    {
        var tokenOptions = TokenOptionsOf(config, workflowId);
        var tokenSettings = Options.Create(tokenOptions);
        var rootKey = EcdsaKeys.PrivateEncrypted(tokenSettings, new Prompting(passphrase));
        if (!rootKey.IsOk)
        {
            throw new InvalidOperationException(rootKey.Violation!.Message);
        }

        using var root = rootKey.Value!;
        CheckPair(root, tokenSettings);
        var scope = new TokenScope(workflowId, roles, null, time.GetUtcNow() + GrantLifetime);
        var grant = TokenAttenuation.MintRoot(root, scope, time);
        return grant.IsOk ? grant.Value! : throw new InvalidOperationException(grant.Violation!.Message);
    }

    internal static string WorkflowIdOf(IConfiguration config) =>
        config[WorkflowKey] ?? config["workflow-id"] ?? config.GetSection("Workflows").GetChildren().Select(c => c.Key).FirstOrDefault() ?? "default";

    // The signing key settings the run uses: an explicit --private-key, then Session:PrivateKeyPath, then the key setup generated in
    // --keys-dir (or the default keys dir). OpenGrant and the agent deny rules both read the path from here, so a key opened from a
    // directory is always a directory the agent is denied.
    internal static TokenOptions TokenOptionsOf(IConfiguration config, string workflowId)
    {
        var options = config.GetSection(WorkflowComposition.SessionSection).Get<TokenOptions>() ?? new TokenOptions();
        if (config["private-key"] is { Length: > 0 } given)
        {
            options.PrivateKeyPath = given;
        }
        else if (string.IsNullOrWhiteSpace(options.PrivateKeyPath))
        {
            options.PrivateKeyPath = SigningKeys.DefaultPrivateKeyPath(options.PublicKeyPath, config["keys-dir"] ?? SigningKeys.DefaultKeysDir, workflowId);
        }

        return options;
    }

    // For the deny rules: a path that cannot be resolved here is reported by OpenGrant when the run starts, not by building the agent options.
    private static string? PrivateKeyPathOrNull(IConfiguration config)
    {
        try
        {
            return TokenOptionsOf(config, WorkflowIdOf(config)).PrivateKeyPath;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // The agents' servers trust the configured public key: a private key that is not its pair would make every agent token fail late.
    private static void CheckPair(ECDsa root, IOptions<TokenOptions> settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Value.PublicKeyPath))
        {
            return;
        }

        using var publicKey = (ECDsa)((ECDsaSecurityKey)EcdsaKeys.Public(settings)).ECDsa;
        var mine = root.ExportParameters(false).Q;
        var theirs = publicKey.ExportParameters(false).Q;
        if (!mine.X!.AsSpan().SequenceEqual(theirs.X) || !mine.Y!.AsSpan().SequenceEqual(theirs.Y))
        {
            throw new InvalidOperationException($"{EcdsaKeys.PrivateSetting} '{settings.Value.PrivateKeyPath}' is not the pair of {EcdsaKeys.PublicSetting} '{settings.Value.PublicKeyPath}'.");
        }
    }

    // Names the prompt the same way the minter does.
    private sealed class Prompting(IPassphraseSource inner) : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => inner.Read(MintTokenHost.PassphrasePrompt);
    }

    private static WorktreeLayout Layout(WorktreeOptions o) => new(o.RepoRoot, o.BranchPattern, o.PathPattern);

    private static string TranscriptDirectory(RunOptions options) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.Log.Path ?? DefaultLogPath))!, "transcripts");

    private static IAgentAdapter CreateAdapter(IServiceProvider sp, string kind, AgentOptions agent, string transcripts)
    {
        var runner = sp.GetRequiredService<IStreamingCommandRunner>();
        var factory = sp.GetRequiredService<AgentSessionFactory>();
        return kind switch
        {
            AgentKinds.Cli => new CliAgentAdapter(new CliAgentOptions(agent.Command, agent.Args, transcripts), runner, factory),
            AgentKinds.Acp => new AcpAgentAdapter(runner, factory, new AcpAgentOptions(agent.Command, agent.Args) { TranscriptDirectory = transcripts }, sp.GetRequiredService<TimeProvider>()),
            _ => throw new InvalidOperationException($"Unknown agent kind '{kind}'."),
        };
    }

    // The agent's own server is the Mcp executable (McpLaunch). Run:Server:Command/Args override it (a published binary elsewhere).
    internal static AgentSessionOptions SessionOptions(IConfiguration config)
    {
        var launch = McpLaunch.From(config);
        var (command, args) = (launch.Command, launch.Args.ToArray());
        if (config[HostBuilders.EnvFileKey] is { Length: > 0 } envFile)
        {
            args = [.. args, "--" + HostBuilders.EnvFileKey, Path.GetFullPath(envFile)];
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in config.AsEnumerable())
        {
            if (value is { Length: > 0 } && ForwardedSections.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)) && !SecretNames.Any(s => key.Contains(s, StringComparison.OrdinalIgnoreCase)))
            {
                env[key.Replace(":", "__", StringComparison.Ordinal)] = value;
            }
        }

        if (config[$"{WorkflowComposition.SessionSection}:PublicKeyPath"] is { Length: > 0 } publicKey)
        {
            env[$"{WorkflowComposition.SessionSection}__PublicKeyPath"] = publicKey;
        }

        // An opted-in passphrase source stays with the launcher: its variable is never inherited and its file's directory is denied.
        var passphrase = config.GetSection(MintTokenHost.PassphraseSection).Get<PassphraseOptions>() ?? new PassphraseOptions();
        var allow = DefaultEnvAllowlist.Concat(config.GetSection("Run:Env:Allow").Get<string[]>() ?? [])
            .Where(n => !string.Equals(n, passphrase.Env, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal).ToList();
        var passphraseFile = passphrase.From.Trim() == PassphraseOptions.FileSource ? passphrase.File : null;
        var keyDirs = new[] { PrivateKeyPathOrNull(config), config[$"{WorkflowComposition.SessionSection}:PublicKeyPath"], passphraseFile }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetDirectoryName(Path.GetFullPath(p!))!)
            .Append(SigningKeys.DefaultKeysDir)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return new AgentSessionOptions(command, args, env, allow, keyDirs);
    }

    private static class AgentKinds
    {
        public const string Cli = "cli";
        public const string Acp = "acp";

        public static readonly string[] Known = [Cli, Acp];
    }

    private sealed class Roster(IServiceProvider services, RunOptions options) : IRunRoster
    {
        public IReadOnlySet<string> AgentRoles() => services.GetRequiredService<EngineWorld>().Access.AgentRoles;

        public IReadOnlyList<string> Problems()
        {
            var problems = new List<string>();
            foreach (var (name, agent) in options.Agents.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                if (!AgentKinds.Known.Contains(agent.Kind, StringComparer.OrdinalIgnoreCase))
                {
                    problems.Add($"Run:Agents:{name}:Kind '{agent.Kind}' is unknown. Known: {string.Join(", ", AgentKinds.Known)}.");
                }
            }

            return problems;
        }
    }

    // Lines go to the operator as they happen, from many tasks at once.
    private sealed class LockedReport(TextWriter writer) : IRunReport
    {
        public void Report(string message)
        {
            lock (writer)
            {
                writer.WriteLine(message);
            }
        }
    }
}

// Adapter for one agent kind. The scheduler picks it by kind; the role then picks the configured agent behind it
// (two roles may use two commands of the same kind). It also fills the launch's Prompt and WorkDir, which the scheduler leaves empty.
public sealed class AgentRouter(
    string kind,
    RunOptions options,
    IRunWork work,
    EngineRunSessions sessions,
    WorktreeLayout layout,
    Func<string, AgentOptions, IAgentAdapter> create) : IAgentAdapter
{
    private readonly Dictionary<string, IAgentAdapter> _agents = [];

    public string Kind => kind;

    public async Task<AgentExit> RunAsync(AgentLaunch launch, IProgress<AgentProgress> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launch);
        if (options.AgentFor(launch.Role) is not Outcome<ResolvedAgent>.Ok { Value: var agent })
        {
            return new AgentExit(ExitKind.Failed);
        }

        var snapshot = await work.SnapshotAsync(launch.Item, ct);
        var context = await sessions.For(launch.Role, launch.Actor).Context.RunAsync(launch.Item, snapshot.State, null, false, ct);
        if (!context.IsOk)
        {
            return new AgentExit(ExitKind.Failed);
        }

        var view = context.Value!;
        var workDir = layout.Configured && Directory.Exists(layout.Absolute(launch.Item)) ? layout.Absolute(launch.Item)
            : layout.Configured ? layout.RepoRoot
            : Environment.CurrentDirectory;
        return await Inner(agent).RunAsync(launch with { Prompt = PromptBuilder.Build(options.TemplateFor(launch.Role) ?? PromptBuilder.DefaultTemplate, PromptContext.Create(view, launch.Role, snapshot, options.Prompt.Variables)), WorkDir = workDir }, progress, ct);
    }

    private IAgentAdapter Inner(ResolvedAgent agent)
    {
        lock (_agents)
        {
            if (!_agents.TryGetValue(agent.Name, out var adapter))
            {
                _agents[agent.Name] = adapter = create(kind, agent.Agent);
            }

            return adapter;
        }
    }
}
