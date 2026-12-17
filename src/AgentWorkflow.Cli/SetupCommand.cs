using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Cli.Hosting;
using Microsoft.Extensions.Configuration;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Composition;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Cli;

// `setup [--dir .] [--client claude,cursor,vscode,generic] [--store file|obsidian] [--store-root <abs dir>] [--workflow <path>] [--preset <name>] [--list-presets] [--id-prefix <P>] [--source <nuget feed>]
//  [--commands <catalog.yaml>] [--repo-root <abs dir>] [--keys-dir <dir>] [--obsidian-command C] [--notes-folder F] [--plan-log <dir>]`: one command wires a project for agents in one or more AI tools.
// The store defaults to `file` (notes under <dir>/.agentworkflow/items); `obsidian` drives the Obsidian CLI (`--obsidian-command`, default `obsidian`) over `--notes-folder`, and keeps its plan log in `--plan-log` (default <dir>/.agentworkflow/plans).
//   .agentworkflow/local.env   every server setting, incl. the ES256 key paths (gitignored); the one source all tools share
//   ~/.agentworkflow/keys/     the ES256 key pair (--keys-dir), outside the project; the private key is owner-only
//   per tool (clients.json)    MCP server entry, agent loop instructions, skills and the docs they point at
// No --client: tools are detected from their folders/files; none found = generic (AGENTS.md, .agents/skills, a config snippet).
// No workflow at the workflow path: the named --preset (else the catalog's first) is written there with its schema files, never over an existing file;
// an existing file with other content is a conflict (exit 1, nothing written). An existing workflow is kept whole.
// A preset write also puts its command catalog at <workflow dir>/commands.yaml and sets Commands__Path, unless --commands, local.env or the environment already names one.
// The work-item ID prefix is read from the workflow's root `id-prefix:` keys: set = reported, unset = asked (interactive stdin) or taken from
// --id-prefix and written into the roots that have none; non-interactive without the flag changes nothing.
// Re-runnable: files setup owns (block, docs, skills) are overwritten; JSON files are merged, never replaced;
// a client JSON file setup cannot merge into stops it before the first write; an existing key pair is kept. --source adds `--add-source <feed>` to the server args (needed while the
// package is not on a feed the project's NuGet.config reaches). Setup refuses (exit 1, nothing written) when `aw` is not on PATH, or on Windows when the hook shell would not find it. An explicit --workflow that does not exist fails unless --preset is given; a missing defaulted one is written from the default preset.
public static class SetupCommand
{
    // The command name the hook entries, the dashboard task and the next-step text use; the PATH check looks up this same name.
    public const string CliCommand = "aw";
    public const string PackageName = "AgentWorkflow.Cli";
    private const string ServerName = "workflow";
    private const string OperatorServerName = "workflow-operator";
    private const string PluginRoot = "${CLAUDE_PLUGIN_ROOT}";
    private const string DefaultPlanLog = ".agentworkflow/plans";
    private const string DefaultWorkflow = "workflows/default.workflow.yaml";
    private const string FileStore = "file";
    private const string ObsidianStore = "obsidian";
    private const string DefaultStoreRoot = ".agentworkflow/items";
    private const string GitignoreEntry = ".agentworkflow/";
    private const string LocalEnv = ".agentworkflow/local.env";
    private const string BlockBegin = "<!-- agentworkflow:begin -->";
    private const string BlockEnd = "<!-- agentworkflow:end -->";
    private const string GenericClient = "generic";
    private const string DashboardTask = "Workflow dashboard";
    private const string PublicKeyKey = "Session__PublicKeyPath";
    private const string PrivateKeyKey = "Session__PrivateKeyPath";

    private static readonly string[] LocalEnvHeader =
    [
        "AgentWorkflow server settings, written by `setup`. Read via --env-file; it overrides real env vars for every key it defines.",
        "Holds the public key path, never key material. Whoever reads the private key file can mint any role: keep it out of agent reach.",
    ];

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public const string Usage = """
        usage: setup [--dir <project>] [--client claude,cursor,vscode,generic] [--store file|obsidian] [--store-root <abs dir>]
                     [--workflow <path>] [--preset <name>] [--list-presets] [--id-prefix <P>] [--commands <catalog.yaml>] [--repo-root <abs dir>]
                     [--keys-dir <dir>] [--key-name <name>] [--obsidian-command <cmd>] [--notes-folder <name>]
                     [--plan-log <dir>] [--source <nuget feed>] [--encrypt-key]
          --dir       project to wire (default the current directory)
          --client    comma list of AI tools to wire; default: detected from .claude/CLAUDE.md/.mcp.json, .cursor, .vscode, else generic
          --store     file (default; notes under <dir>/.agentworkflow/items) or obsidian
          --store-root  file store folder (Store:File:Root)
          --workflow  workflow definition (default workflows/default.workflow.yaml); an explicit path that does not exist fails unless --preset is given
          --preset    workflow to write when none exists at the workflow path: a name from --list-presets (default: the first); an existing workflow is kept, and so is any existing file the same as the preset's; a differing one is an error and nothing is written
          --list-presets  print the preset names and descriptions, write nothing
          --id-prefix work-item ID prefix written into roots that have none; asked on an interactive terminal when omitted
          --commands  command catalog (Commands:Path)
          --repo-root repository root for {repo}/{worktree} commands (Worktree:RepoRoot)
          --keys-dir  where the ES256 key pair lives (default ~/.agentworkflow/keys); refused inside the project
          --key-name  key file name (a plain file name); default: kept from an earlier run, else the project folder's name
          --obsidian-command  Obsidian CLI command (default obsidian); with --store obsidian
          --notes-folder  Obsidian folder for work items (default "work-items"); with --store obsidian
          --plan-log  folder for the plan log (default <dir>/.agentworkflow/plans); with --store obsidian
          --source    NuGet feed added to the server args as --add-source; ignored when Run:Server:Command is set
          --encrypt-key  encrypt an existing plaintext private key in place with a passphrase (new keys are always created encrypted)
        The private key is passphrase-encrypted and setup asks for the passphrase on the console. Without a console set Session__Passphrase__From to env or file (opt-in).
        Setup warns when agents share your OS account (Run:Isolation same-account, the default) or the key is plaintext or readable by others; declare Run:Isolation sandbox once agents run in their own sandbox.
        writes .agentworkflow/local.env (every server setting, gitignored), the key pair, each tool's MCP entry, agent block, docs and skills.
        Re-runnable: files setup owns are overwritten, JSON files are merged, an existing key pair is kept.
        For Claude Code, when the workflow gives a type a `file-scope:` part, adds the fail-closed file-scope hook to .claude/settings.json if it has no file-scope entry,
        and points the --env-file of an entry with a literal path at this project's local.env; the hook reads AGENT_ROLE and AGENT_ACTOR from the agent's environment.
        A workflow without file scope gets no hook: it would block every edit. Setup lists the file-scope entries it finds as `guards:` lines.
        A client JSON file that is not a JSON object or has a duplicate key, or a hooks value of the wrong shape, stops setup with nothing written.
        An existing fail-open file-scope hook entry of a shipped shape in .claude/settings.json is rewritten to the fail-closed command; any other scope entry that is not fail-closed is kept with a warning.
        Refuses to run when the aw command is not on PATH: the hook entries run it by name, and a missing command means the hooks do not run.
        On Windows it also refuses when no PATH folder holds aw, aw.exe or aw.cmd: the hook shell (Git Bash) ignores PATHEXT.
        """;

    public static bool Matches(IReadOnlyList<string> args) => args is ["setup", ..];

    // Setup writes files, so a help request must never reach Run.
    public static bool IsHelp(IReadOnlyList<string> args) => args.Skip(1).Any(a => a is "--help" or "-h" or "-?" or "help");

    // Interactive stdin only (null = piped or no input): the prompt never blocks a script. A blank answer skips.
    private static string? Ask(TextReader? stdin, TextWriter stdout)
    {
        if (stdin is null)
        {
            return null;
        }

        stdout.Write("Work-item ID prefix for this project (for example PROJ; blank to skip): ");
        var answer = stdin.ReadLine()?.Trim();
        return string.IsNullOrEmpty(answer) ? null : answer;
    }

    public static string[] Options(string[] args) => Matches(args) ? args[1..] : args;

    public static int Run(string[] options, ISetupAssets assets, IReadOnlyList<ClientProfile> profiles, TextWriter stdout, TextWriter stderr, TextReader? stdin = null, string? searchPath = null, IPassphraseSource? passphrase = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            if (options.Contains("--list-presets"))
            {
                var listed = Presets.Catalog(assets);
                stdout.WriteLine(listed.Count == 0 ? "no presets in this build" : "presets (the first is written when none is named):");
                foreach (var line in Presets.Lines(listed))
                {
                    stdout.WriteLine(line);
                }

                return 0;
            }

            // Hook entries run `aw` by name; a missing command makes the hook not run, which lets every edit through. Fail closed here.
            if (!CommandOnPath.ExistsInCurrentProcess(CliCommand, searchPath))
            {
                stderr.WriteLine($"setup: `{CliCommand}` is not on PATH. The hook entries run it by name; without it the hooks do not run and edits are not blocked. Install it with `dotnet tool install --global {PackageName} --prerelease` (add `--add-source <feed>` while the package is not on nuget.org), or save the release file {PackageName} as `{CliCommand}` in a PATH folder, then re-run. Nothing written.");
                return 1;
            }

            if (!CommandOnPath.ExistsInHookShell(CliCommand, searchPath ?? Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows()))
            {
                stderr.WriteLine($"setup: the hook shell (Git Bash) would not find `{CliCommand}`: no `{CliCommand}`, `{CliCommand}.exe` or `{CliCommand}.cmd` in a PATH folder, and it ignores PATHEXT, so the file-scope hook would block every edit. Add the dotnet tools folder holding `{CliCommand}.cmd` (%USERPROFILE%\\.dotnet\\tools) to PATH, then re-run. Nothing written.");
                return 1;
            }

            var config = new ConfigurationBuilder().AddCommandLine(options).Build();
            var dir = Path.GetFullPath(config["dir"] ?? ".");
            if (!TrySelect(config["client"], profiles, dir, stderr, out var clients, out var detected))
            {
                return 1;
            }

            var envPath = Path.GetFullPath(LocalEnv, dir);
            var values = Existing(envPath);
            // Old Obsidian__X / Obsidian:X keys become the store's declared env names; a key already in the new form wins.
            foreach (var (oldKey, newKey) in StoreModules.MigrateLegacy(values))
            {
                stdout.WriteLine($"migrated {oldKey} to {newKey}");
            }

            var store = (config["store"] ?? Get(values, "Store__Kind") ?? FileStore).ToLowerInvariant();
            if (store is not (FileStore or ObsidianStore))
            {
                stderr.WriteLine($"setup: --store '{store}' is not one of: {FileStore}, {ObsidianStore}. Nothing written.");
                return 1;
            }

            var workflow = Path.GetFullPath(config["workflow"] ?? Get(values, "Workflows__default__Path") ?? DefaultWorkflow, dir);
            var catalog = Presets.Catalog(assets);
            Presets.Preset? preset = null;
            if (config["preset"] is { } presetName)
            {
                preset = Presets.Find(catalog, presetName);
                if (preset is null)
                {
                    stderr.WriteLine($"setup: unknown preset '{presetName}'. Presets: {string.Join(", ", catalog.Select(p => p.Name))}. Nothing written.");
                    return 1;
                }
            }

            if (!File.Exists(workflow))
            {
                if (preset is null && config["workflow"] is not null)
                {
                    stderr.WriteLine($"setup: --workflow '{workflow}' does not exist. Nothing written.");
                    return 1;
                }

                // Neither --preset nor --workflow: the catalog's first preset is the default.
                preset ??= catalog.FirstOrDefault();
            }

            IReadOnlyList<Presets.Target> presetTargets = [];
            Presets.Target? starter = null;
            if (preset is not null && !File.Exists(workflow))
            {
                presetTargets = Presets.Targets(assets, preset, workflow);
                if (config["commands"] is null && string.IsNullOrWhiteSpace(Layered(values, options)["Commands:Path"]))
                {
                    starter = Presets.CommandsTarget(assets, preset, workflow);
                    presetTargets = [.. presetTargets, starter];
                }

                var conflicts = Presets.Conflicts(presetTargets);
                if (conflicts.Count > 0)
                {
                    stderr.WriteLine($"setup: preset '{preset.Name}' would overwrite existing files with different content: {string.Join(", ", conflicts)}. Move them or choose another --workflow. Nothing written.");
                    return 1;
                }
            }

            var flagPrefix = config["id-prefix"];
            if (flagPrefix is not null && IdPrefix.Problem(flagPrefix) is { } flagProblem)
            {
                stderr.WriteLine($"setup: --id-prefix {flagProblem} Nothing written.");
                return 1;
            }

            string? newPrefix = null;
            var workflowText = File.Exists(workflow) ? File.ReadAllText(workflow) : presetTargets.FirstOrDefault()?.Content;
            if (workflowText is not null)
            {
                var scan = IdPrefix.Read(workflowText);
                if (scan.Unset == 0 && scan.Set.Count > 0)
                {
                    stdout.WriteLine($"ID prefix: {string.Join(", ", scan.Set)} (from {workflow})");
                }
                else if (scan.Unset > 0)
                {
                    newPrefix = flagPrefix ?? Ask(stdin, stdout);
                    if (newPrefix is not null && IdPrefix.Problem(newPrefix) is { } askProblem)
                    {
                        stderr.WriteLine($"setup: ID prefix {askProblem} Nothing written.");
                        return 1;
                    }

                    if (newPrefix is null)
                    {
                        stdout.WriteLine($"ID prefix: not set in {workflow}; re-run setup interactively or with --id-prefix <P> to set it.");
                    }
                }
            }
            else
            {
                stdout.WriteLine($"ID prefix: not set; setup asks for it once a workflow exists at {workflow}.");
            }

            var keysDir = Path.GetFullPath(config["keys-dir"] ?? KeptKeysDir(values) ?? SigningKeys.DefaultKeysDir, dir);
            var repoRoot = config["repo-root"] ?? Get(values, "Worktree__RepoRoot");
            if (IsInside(keysDir, dir) || (repoRoot is not null && IsInside(keysDir, Path.GetFullPath(repoRoot, dir))))
            {
                stderr.WriteLine($"setup: --keys-dir '{keysDir}' is inside the project; the private key must live outside it (default {SigningKeys.DefaultKeysDir}). Nothing written.");
                return 1;
            }

            // Before the first write: a file setup cannot merge into must stop it with nothing changed.
            var declaresFileScope = workflowText is not null && ScopeHook.DeclaresFileScope(workflowText);
            if (ClientFileProblem(clients, dir, declaresFileScope) is { } fileProblem)
            {
                stderr.WriteLine($"setup: {fileProblem}. Fix or move the file, then re-run. Nothing written.");
                return 1;
            }

            stdout.WriteLine($"clients: {string.Join(", ", clients.Select(c => c.Name))}{(detected ? " (detected; choose with --client)" : "")}");
            values["Store__Kind"] = store;
            if (store == ObsidianStore)
            {
                values["Store__Obsidian__Command"] = config["obsidian-command"] ?? Get(values, "Store__Obsidian__Command") ?? ObsidianDefault("Command");
                values["Store__Obsidian__Folder"] = config["notes-folder"] ?? Get(values, "Store__Obsidian__Folder") ?? ObsidianDefault("Folder");
                var plans = Path.GetFullPath(config["plan-log"] ?? Get(values, "Engine__PlanLogPath") ?? DefaultPlanLog, dir);
                Directory.CreateDirectory(plans);
                values["Engine__PlanLogPath"] = plans;
            }
            else
            {
                var root = Path.GetFullPath(config["store-root"] ?? Get(values, "Store__File__Root") ?? DefaultStoreRoot, dir);
                Directory.CreateDirectory(root);
                values["Store__File__Root"] = root;
            }

            values["Workflows__default__Path"] = workflow;
            SetPath(values, "Commands__Path", config["commands"] ?? starter?.Path, dir);
            SetPath(values, "Worktree__RepoRoot", config["repo-root"], dir);
            var (keyName, derived) = KeyName(config["key-name"], values, dir);
            if (SigningKeys.NameProblem(keyName) is { } nameProblem)
            {
                stderr.WriteLine($"setup: --key-name {nameProblem} Nothing written.");
                return 1;
            }

            var settings = Layered(values, options);
            var passphraseOptions = settings.GetSection(MintTokenHost.PassphraseSection).Get<PassphraseOptions>() ?? new PassphraseOptions();
            if (passphraseOptions.Problem("Session") is { } passphraseProblem)
            {
                stderr.WriteLine($"setup: {passphraseProblem} Nothing written.");
                return 1;
            }

            var isolation = settings["Run:Isolation"] ?? RunOptions.SameAccount;
            if (isolation is not (RunOptions.SameAccount or RunOptions.Sandbox))
            {
                stderr.WriteLine($"setup: Run:Isolation must be {RunOptions.SameAccount} or {RunOptions.Sandbox}, was '{isolation}'. Nothing written.");
                return 1;
            }

            var source = PassphraseSources.From(passphraseOptions, passphrase ?? new ConsolePassphrase(), line => stderr.WriteLine($"WARNING: {line}"), "Session");
            if (!source.IsOk)
            {
                stderr.WriteLine($"setup: {source.Violation!.Message}. Nothing written.");
                return 1;
            }

            var prompting = new PromptedPassphrase(source.Value!, MintTokenHost.PassphrasePrompt);
            var privateKeyPath = Path.Combine(keysDir, keyName + SigningKeys.PrivateSuffix);
            if (options.Contains("--encrypt-key"))
            {
                var migrated = SigningKeyFiles.Encrypt(privateKeyPath, prompting);
                if (!migrated.IsOk)
                {
                    stderr.WriteLine($"setup: {migrated.Violation!.Message} Nothing written.");
                    return 1;
                }

                stdout.WriteLine(migrated.Value ? $"encrypted the private key {privateKeyPath}" : $"the private key {privateKeyPath} was already encrypted");
            }

            var keys = SigningKeys.Ensure(keysDir, keyName, prompting);
            stdout.WriteLine($"{(keys.Created ? "generated" : "kept")} ES256 key pair {keys.PrivateKeyPath} (private, passphrase-encrypted, owner-only) and {keys.PublicKeyPath}");
            if (keys.SharedWarning is not null)
            {
                stderr.WriteLine($"WARNING: {keys.SharedWarning}");
            }

            foreach (var warning in KeyExposure(keys.PrivateKeyPath, isolation))
            {
                stderr.WriteLine($"WARNING: {warning}");
            }

            if (derived && !keys.Created)
            {
                stderr.WriteLine($"WARNING: key pair '{keyName}' already existed and was kept. If it belongs to another project, re-run with --key-name <unique name>.");
            }

            values[PublicKeyKey] = keys.PublicKeyPath;
            // Agents read local.env; a private key path there tells them what to read to mint any role.
            values.Remove(PrivateKeyKey);

            if (presetTargets.Count > 0)
            {
                Presets.Write(presetTargets);
                stdout.WriteLine($"wrote workflow {workflow} (preset {preset!.Name})");
                foreach (var line in Presets.Summary(presetTargets[0].Content))
                {
                    stdout.WriteLine($"  {line}");
                }

                if (starter is not null)
                {
                    stdout.WriteLine($"wrote command catalog {starter.Path} (.NET checks; edit it for another stack)");
                }
            }
            else if (File.Exists(workflow))
            {
                stdout.WriteLine($"kept existing workflow {workflow}");
            }

            EnsureGitignore(Path.Combine(dir, ".gitignore"), stdout, dir);
            Write(envPath, EnvFile.Format(values, LocalEnvHeader), stdout, dir);

            // Layered again: values now holds the public key path, and Run:Server:* picks the entry's server.
            var launch = McpLaunch.From(Layered(values, options), config["source"]);

            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var client in clients)
            {
                WriteClient(client, dir, envPath, launch, assets, written, Path.GetDirectoryName(keys.PrivateKeyPath)!, declaresFileScope, stdout);
            }

            if (newPrefix is not null)
            {
                File.WriteAllText(workflow, IdPrefix.Apply(File.ReadAllText(workflow), newPrefix));
                stdout.WriteLine($"ID prefix: {IdPrefix.Normalize(newPrefix)} (written to {workflow})");
            }

            if (!File.Exists(workflow))
            {
                stderr.WriteLine($"WARNING: no workflow at {workflow}; the server will not start until it exists. Use the author-workflow skill, or re-run with --workflow <path>.");
            }

            stdout.WriteLine("done. Next:");
            foreach (var client in clients)
            {
                stdout.WriteLine($"  {client.Name}: {client.Next}");
            }

            if (declaresFileScope && clients.Any(InstallsScopeHook))
            {
                stdout.WriteLine($"  file-scope hook: it reads {ScopeHook.RoleVariable} and {ScopeHook.ActorVariable}. `{CliCommand} run` sets both for each agent; an agent you start by hand needs both set before it starts, or its edits are blocked.");
            }

            stdout.WriteLine($"  then mint one token per agent ({CliCommand} is the {PackageName} package): {CliCommand} mint-token --env-file {LocalEnv} --workflow default --role <role> --actor <name>");
            stdout.WriteLine($"warning: {keys.PrivateKeyPath} is not recorded in local.env; mint-token finds it next to the public key. Whoever reads it can mint any role. Agents run as you and can read it: deny it in their host permissions.");
            return 0;
        }
        catch (Exception e)
        {
            stderr.WriteLine($"setup failed: {e.Message}");
            return 1;
        }
    }

    // Same layering as run and the tool verbs: env vars, then local.env, then options.
    private static IConfigurationRoot Layered(Dictionary<string, string?> values, string[] options) =>
        new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddInMemoryCollection(values.Select(kv => new KeyValuePair<string, string?>(kv.Key.Replace("__", ":"), kv.Value)))
            .AddCommandLine(options)
            .Build();

    private static bool TrySelect(string? requested, IReadOnlyList<ClientProfile> profiles, string dir, TextWriter stderr, out List<ClientProfile> clients, out bool detected)
    {
        detected = string.IsNullOrWhiteSpace(requested);
        if (detected)
        {
            clients = [.. profiles.Where(p => p.Detect.Any(d => Path.Exists(Path.Combine(dir, d))))];
            if (clients.Count == 0)
            {
                clients = [.. profiles.Where(p => p.Name == GenericClient)];
            }

            return true;
        }

        var names = requested!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var unknown = names.Where(n => profiles.All(p => !string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
        clients = [.. profiles.Where(p => names.Contains(p.Name, StringComparer.OrdinalIgnoreCase))];
        if (unknown.Count == 0 && clients.Count > 0)
        {
            return true;
        }

        stderr.WriteLine($"setup: --client '{requested}' must be a comma list of: {string.Join(", ", profiles.Select(p => p.Name))}. Nothing written.");
        return false;
    }

    // The store module's own default, so setup never writes one that differs from what an unset key means.
    private static string ObsidianDefault(string setting) =>
        StoreModules.All.Single(m => m.Kind == ObsidianStore).Settings.Single(s => s.Name == setting).Default!;

    // A value given on the command line wins, then the existing one; absent stays absent (the capability is optional).
    private static void SetPath(Dictionary<string, string?> values, string key, string? given, string dir)
    {
        var path = given ?? Get(values, key);
        if (path is not null)
        {
            values[key] = Path.GetFullPath(path, dir);
        }
    }

    private static Dictionary<string, string?> Existing(string envPath)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(envPath))
        {
            foreach (var (k, v) in EnvFile.Read(envPath))
            {
                values[k] = v;
            }
        }

        return values;
    }

    private static void WriteClient(
        ClientProfile client,
        string dir,
        string envPath,
        McpLaunch launch,
        ISetupAssets assets,
        HashSet<string> written,
        string keysDir,
        bool declaresFileScope,
        TextWriter stdout)
    {
        var mcpPath = Path.Combine(dir, client.McpConfig);
        Write(mcpPath, ToText(WithServer(ReadJson(mcpPath), client, launch, client.EnvFileArg ?? envPath)), stdout, dir);

        if (client.TasksConfig is not null)
        {
            var tasksPath = Path.Combine(dir, client.TasksConfig);
            Write(tasksPath, ToText(WithDashboardTask(ReadJson(tasksPath), client.EnvFileArg ?? envPath)), stdout, dir);
        }

        if (SettingsFile(client) is { } settingsFile)
        {
            var settingsPath = Path.Combine(dir, settingsFile);
            var current = ReadJson(settingsPath);
            if (client.Deny is { Count: > 0 })
            {
                current = WithDeny(current, client.Deny.Select(r => r.Replace("{keys}", KeysPattern(keysDir), StringComparison.Ordinal)));
            }

            var (settings, report) = InstallsScopeHook(client) && declaresFileScope
                ? ScopeHook.Install(current, client.ScopeHookMatcher!, envPath)
                : ScopeHook.Rewrite(current);
            Write(settingsPath, ToText(settings), stdout, dir);
            foreach (var line in report)
            {
                stdout.WriteLine($"{settingsFile}: {line}");
            }

            if (InstallsScopeHook(client))
            {
                var guards = ScopeHook.Guards(settings);
                foreach (var guard in guards.Count > 0 ? guards : ["none (the workflow declares no file scope, so no file-scope hook is installed)"])
                {
                    stdout.WriteLine($"guards: {settingsFile}: {guard}");
                }
            }
        }

        // The block links docs/agents/ from the repo root; setup writes the guides under the client's docs dir.
        var block = assets.Docs["agent-block.md"].Replace("](docs/agents/", $"]({client.Docs}/docs/agents/", StringComparison.Ordinal);
        if (client.ImportBlock is not null)
        {
            Write(Path.Combine(dir, client.ImportBlock), block, stdout, dir);
            EnsureImport(Path.Combine(dir, client.Instructions), "@" + client.ImportBlock, stdout, dir);
        }
        else if (written.Add(client.Instructions))
        {
            EnsureBlock(Path.Combine(dir, client.Instructions), block, stdout, dir);
        }

        if (written.Add(client.Docs))
        {
            foreach (var (name, content) in assets.Docs)
            {
                Write(Path.Combine(dir, client.Docs, "docs", name), content, stdout, dir);
            }
        }

        if (written.Add(client.Skills))
        {
            foreach (var (name, content) in assets.Skills)
            {
                Write(Path.Combine(dir, client.Skills, name), content.Replace(PluginRoot, client.Docs, StringComparison.Ordinal), stdout, dir);
            }
        }
    }

    private static bool InstallsScopeHook(ClientProfile client) => client is { PermissionsConfig: not null, ScopeHookMatcher: not null };

    // The permission file, when setup has something to merge into it.
    private static string? SettingsFile(ClientProfile client) =>
        client.Deny is { Count: > 0 } || InstallsScopeHook(client) ? client.PermissionsConfig : null;

    private static string? ClientFileProblem(IReadOnlyList<ClientProfile> clients, string dir, bool declaresFileScope)
    {
        var merged = clients.SelectMany(c => new[] { c.McpConfig, c.TasksConfig, SettingsFile(c) }).OfType<string>();
        if (UnreadableJson(merged.Select(p => Path.GetFullPath(p, dir))) is { } unreadable)
        {
            return $"{unreadable} is not a JSON object";
        }

        foreach (var client in clients.Where(c => declaresFileScope && InstallsScopeHook(c)))
        {
            var path = Path.GetFullPath(client.PermissionsConfig!, dir);
            if (ScopeHook.ShapeProblem(ReadJson(path)) is { } shape)
            {
                return $"{path}: {shape}";
            }
        }

        return null;
    }

    // The first existing file that is not a JSON object.
    private static string? UnreadableJson(IEnumerable<string> paths) => paths.FirstOrDefault(path =>
    {
        try
        {
            ReadJson(path);
            return false;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException)
        {
            return true;
        }
    });

    // Two entries, one tool surface each: the agents' server, and the operator server the orchestrator calls for the workflow-wide reads.
    // The entries hold no values: args end with --env-file. Under dnx, `--` first ends dnx's own options.
    private static JsonObject WithServer(JsonObject root, ClientProfile client, McpLaunch launch, string envFile)
    {
        var servers = root[client.ServersKey] as JsonObject ?? [];
        servers[ServerName] = Entry(client, launch, envFile, []);
        servers[OperatorServerName] = Entry(client, launch, envFile, ["--Server:Profile", "operator"]);
        root[client.ServersKey] = servers;
        return root;
    }

    private static JsonObject Entry(ClientProfile client, McpLaunch launch, string envFile, string[] extra)
    {
        var entry = new JsonObject();
        if (client.Type is not null)
        {
            entry["type"] = client.Type;
        }

        entry["command"] = launch.Command;
        var args = new JsonArray([.. launch.Args.Select(a => (JsonNode?)JsonValue.Create(a))]);
        args.Add("--env-file");
        args.Add(envFile);
        foreach (var arg in extra)
        {
            args.Add(arg);
        }

        entry["args"] = args;
        return entry;
    }


    // Keeps the agent host from reading the signing key or minting: adds the rules to permissions.deny, leaving the user's own entries.
    // A permission rule is a guard, not a boundary: only keeping the key unreadable by the agent's OS user is.
    private static JsonObject WithDeny(JsonObject root, IEnumerable<string> rules)
    {
        var permissions = root["permissions"] as JsonObject ?? [];
        var deny = permissions["deny"] as JsonArray ?? [];
        foreach (var rule in rules.Where(r => !deny.Any(d => d?.GetValue<string>() == r)))
        {
            deny.Add(rule);
        }

        permissions["deny"] = deny;
        root["permissions"] = permissions;
        return root;
    }

    // Home-relative when the key lives under the profile (the default), else absolute from the root.
    private static string KeysPattern(string keysDir)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var relative = Path.GetRelativePath(home, keysDir).Replace('\\', '/');
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? "//" + keysDir.Replace('\\', '/') : "~/" + relative;
    }

    // setup owns the task with this label and replaces it on re-run; the user's other tasks stay.
    // Merging rewrites the file, so comments in an existing tasks.json are lost (same as the MCP config merge).
    private static JsonObject WithDashboardTask(JsonObject root, string envFile)
    {
        // The dashboard is an aw verb, not part of the MCP server.
        var args = new JsonArray();
        foreach (var a in new[] { "dashboard", "--env-file", envFile, "--open" })
        {
            args.Add(a);
        }

        var task = new JsonObject
        {
            ["label"] = DashboardTask,
            ["type"] = "shell",
            ["command"] = CliCommand,
            ["args"] = args,
            ["isBackground"] = true,
            ["problemMatcher"] = new JsonArray(),
            ["presentation"] = new JsonObject { ["reveal"] = "silent", ["panel"] = "dedicated" },
        };
        var tasks = root["tasks"] as JsonArray ?? [];
        var existing = tasks.Select((t, i) => (t, i)).FirstOrDefault(x => x.t?["label"]?.GetValue<string>() == DashboardTask);
        if (existing.t is null)
        {
            tasks.Add(task);
        }
        else
        {
            tasks[existing.i] = task;
        }

        root["tasks"] = tasks;
        root["version"] ??= "2.0.0";
        return root;
    }

    private static void EnsureGitignore(string path, TextWriter stdout, string dir)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : "";
        if (text.Split('\n').Any(l => l.Trim().TrimEnd('/') == GitignoreEntry.TrimEnd('/')))
        {
            return;
        }

        Write(path, text.Length == 0 ? GitignoreEntry + "\n" : text.TrimEnd() + "\n" + GitignoreEntry + "\n", stdout, dir);
    }

    private static void EnsureImport(string path, string import, TextWriter stdout, string dir)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : "";
        if (text.Split('\n').Any(l => l.Trim() == import))
        {
            return;
        }

        Write(path, text.Length == 0 ? import + "\n" : text.TrimEnd() + "\n\n" + import + "\n", stdout, dir);
    }

    // Tools without an import syntax: the block lives between markers and is replaced in place on re-run.
    private static void EnsureBlock(string path, string block, TextWriter stdout, string dir)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : "";
        var section = $"{BlockBegin}\n{block.TrimEnd()}\n{BlockEnd}\n";
        var begin = text.IndexOf(BlockBegin, StringComparison.Ordinal);
        var end = begin < 0 ? -1 : text.IndexOf(BlockEnd, begin, StringComparison.Ordinal);
        var updated = end >= 0
            ? text[..begin] + section + text[(end + BlockEnd.Length)..].TrimStart('\r', '\n')
            : text.Length == 0 ? section : text.TrimEnd() + "\n\n" + section;
        Write(path, updated, stdout, dir);
    }

    private static void Write(string path, string content, TextWriter stdout, string dir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        stdout.WriteLine($"wrote {Path.GetRelativePath(dir, path).Replace('\\', '/')}");
    }

    private static JsonObject ReadJson(string path) =>
        File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false }) as JsonObject
                ?? throw new InvalidDataException($"{path} is not a JSON object")
            : [];

    private static string ToText(JsonObject node) => node.ToJsonString(Pretty) + "\n";

    private static string? Get(IReadOnlyDictionary<string, string?> values, string key) => values.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : null;

    private static string? KeptKeysDir(IReadOnlyDictionary<string, string?> values) =>
        Get(values, PublicKeyKey) is { } existing ? Path.GetDirectoryName(existing) : null;

    // Per-project key files: --key-name, else the name kept from an earlier run, else the project folder's name.
    // Derived is true only for a name freshly made from the folder: that is the one that can collide with another project's key.
    // The AC24 warnings: a plaintext key always warns; with agents in the same OS account (the default) even an encrypted owner-only key warns,
    // and a sandbox declaration silences only that last one. A key readable by other accounts is reported by SigningKeyFiles.
    internal static IReadOnlyList<string> KeyExposure(string privateKeyPath, string isolation)
    {
        var warnings = new List<string>();
        var encrypted = PemKeys.IsEncrypted(privateKeyPath);
        if (encrypted is { IsOk: true, Value: false })
        {
            warnings.Add($"Private key {privateKeyPath} is not passphrase-encrypted. Run `aw setup --encrypt-key` to encrypt it in place.");
        }
        else if (isolation == RunOptions.SameAccount)
        {
            warnings.Add($"Agents run in the same OS account as the key file {privateKeyPath}. The passphrase protects it, but the file is readable by agents; pair them with your own sandbox (see the isolation docs) and set Run:Isolation to sandbox.");
        }

        return warnings;
    }

    // setup's prompt text on whatever source the settings chose.
    private sealed class PromptedPassphrase(IPassphraseSource inner, string text) : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => inner.Read(text);
    }

    private static (string Name, bool Derived) KeyName(string? given, IReadOnlyDictionary<string, string?> values, string dir)
    {
        var kept = Get(values, PublicKeyKey) is { } existing && Path.GetFileName(existing) is { } file && file.EndsWith(SigningKeys.PublicSuffix, StringComparison.Ordinal)
            ? file[..^SigningKeys.PublicSuffix.Length]
            : null;
        return (given ?? kept) is { } chosen ? (chosen, false) : (SigningKeys.NameFromFolder(dir), true);
    }

    private static bool IsInside(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !(relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative));
    }
}
