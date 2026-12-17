using AgentWorkflow.Cli.Orchestration.Options;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Orchestration.Scheduler;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentWorkflow.Cli;

// What the command needs to know about the workflow and the launch setup, answered by the composition root.
public interface IRunRoster
{
    // Roles that hold claims in the workflow.
    IReadOnlySet<string> AgentRoles();

    // Setup problems that would make every launch fail (unknown agent kind, no signing key).
    IReadOnlyList<string> Problems();
}

// `run`: moves ready work through the agents configured under Run:*. Each tick reads the work-item store afresh; the
// launcher claims for the agent, mints it a credential for that one item and starts it. Holds no workflow state.
// Exit 0: the run finished (including nothing to start, or a stop by Ctrl+C or the stop file). Exit 1: invalid
// configuration or a setup problem; nothing was started.
public static class RunCommand
{
    public const string DryRunKey = "dry-run";

    public const string Usage = """
        usage: run [--workflow <id>] [--dry-run] [--env-file <path>] [--private-key <path> | --keys-dir <dir>]
                   [--item <id>]... [--type <type>]... [--priority-at-most <n>] [--max-launches <n>] [--max-tokens <n>]
                   [--prompt-var-<name> <value>]...
          --workflow  registered workflow id (default "default")
          --dry-run   read-only scan: lists what would start and why the rest cannot; claims, mints and writes nothing, and runs no command (a `before` veto is not seen)
          --env-file  KEY=VALUE file with the settings below; also handed to each agent's own server
          --item      only start this item; repeat for several (Run:Filter:Items:<n>)
          --type      only start items of this type; repeat for several (Run:Filter:Types:<n>)
          --priority-at-most  only start items whose priority number is <= n; lower number = sooner; a child uses its top-level
                      parent's priority; an item with no priority is not started (Run:Filter:PriorityAtMost)
          --max-launches  start at most n agents in this run, retries included (Run:MaxLaunches)
          --max-tokens  soft run-wide token cap: no new agent starts once finished agents used n tokens; running agents
                      are not stopped, so the total can overshoot (Run:MaxTotalTokens). Counts cli agents only: acp
                      reports context in use, not usage.
          --prompt-var-<name>  value for {<name>} in the prompt template; beats Run:Prompt:Variables:<name> and wins over
                      a built-in of the same name (Run:Prompt:Variables:<name>)
        filters combine with AND and apply to --dry-run too. A cap that withheld a start is named in the summary.
        config (Run:*; env form Run__Agents__dev__Command):
          Agents:<name>:{Kind(cli|acp),Command,Args}   how to start an agent
          Roles:<role>:{Agent,MaxConcurrent,Limits}     which agent works a role; unmapped roles start nothing
          Roles:<role>:Prompt:Template                  that role's prompt template; overrides Prompt:Template
          Roles:<role>:Prompt:TemplateFile              file holding that role's template; not with Template at the same level
          Prompt:TemplateFile                           file holding the template, read once at start; relative to the working
                                                        directory; unreadable or empty is refused
          Prompt:Variables:<name>                       user value for {<name>}; overlays the built-ins, user wins a clash
          MaxConcurrent                                 agents at once, all roles (default 1)
          Limits:{WallClock,MaxTurns,MaxTokens}         per agent; Roles:<role>:Limits override field by field
          Retry:Max                                     total launches per item without progress, then it escalates (default 2)
          ResumeCounters                                rebuild attempt counters from the run log on start (default false)
          Heartbeat:Fraction, Escalation:Trigger, Prompt:Template, Stop:File, Log:Path
          Env:Allow:<n>, Server:Command, Server:Args    extra inherited variables; how the agent's own server starts
        token caps differ by kind: cli counts input + output + cache-creation tokens (not cache reads); acp reports the
          context in use. acp reports no turns, so MaxTurns is only enforced for cli.
        prompt placeholders: {item} {type} {role} {stage} {context} {feedback} {part:<name>} {field:<name>} {<variable>}.
          A missing part or field fills in "(part '<name>' not available)" or nothing; any other unknown {x} stays as written.
        stop: Ctrl+C, or create the file named by Run:Stop:File.
        """;

    public static bool Matches(IReadOnlyList<string> args) => args is ["run", ..];

    public static bool IsHelp(IReadOnlyList<string> args) => args.Skip(1).Any(a => a is "--help" or "-h" or "-?" or "help");

    // Flags that map to a config key; the repeatable ones take an index (Run:Filter:Items:0, :1, ...).
    private static readonly Dictionary<string, string> ValueFlags = new(StringComparer.Ordinal)
    {
        ["--priority-at-most"] = "Run:Filter:PriorityAtMost",
        ["--max-launches"] = "Run:MaxLaunches",
        ["--max-tokens"] = "Run:MaxTotalTokens",
    };

    private const string PromptVarFlag = "--prompt-var-";
    private const string PromptVariables = "Run:Prompt:Variables:";

    private static readonly Dictionary<string, string> ListFlags = new(StringComparer.Ordinal)
    {
        ["--item"] = "Run:Filter:Items",
        ["--type"] = "Run:Filter:Types",
    };

    // A bare --dry-run is a switch; the command-line provider needs a value for every key. The filter and cap flags
    // become the config keys they set; a repeated list flag takes the next index.
    public static string[] Options(string[] args)
    {
        var rest = Matches(args) ? args[1..] : args;
        var result = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < rest.Length; i++)
        {
            var arg = rest[i];
            var eq = arg.IndexOf('=', StringComparison.Ordinal);
            var name = arg.StartsWith("--", StringComparison.Ordinal) && eq > 0 ? arg[..eq] : arg;
            string? inline = name == arg ? null : arg[(eq + 1)..];
            string? key = null;
            if (name.StartsWith(PromptVarFlag, StringComparison.Ordinal) && name.Length > PromptVarFlag.Length)
            {
                key = PromptVariables + name[PromptVarFlag.Length..];
            }
            else if (ListFlags.TryGetValue(name, out var list))
            {
                var n = counts.GetValueOrDefault(list);
                counts[list] = n + 1;
                key = $"{list}:{n}";
            }
            else if (ValueFlags.TryGetValue(name, out var single))
            {
                key = single;
            }

            if (key is null)
            {
                result.Add(arg);
                if (arg == "--" + DryRunKey && (i + 1 == rest.Length || rest[i + 1].StartsWith("--", StringComparison.Ordinal)))
                {
                    result.Add("true");
                }

                continue;
            }

            result.Add("--" + key);
            if (inline is not null)
            {
                result.Add(inline);
            }
        }

        return [.. result];
    }

    public static async Task<int> RunAsync(Func<IHost> build, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            using var host = build();
            var services = host.Services;
            var options = services.GetRequiredService<RunOptions>();
            var dry = bool.TryParse(services.GetRequiredService<IConfiguration>()[DryRunKey], out var d) && d;
            var roster = services.GetRequiredService<IRunRoster>();

            var problems = Problems(options, roster, dry);
            if (problems.Count > 0)
            {
                foreach (var problem in problems)
                {
                    stderr.WriteLine(problem);
                }

                return 1;
            }

            var work = services.GetRequiredService<IRunWork>();
            var ready = await PreviewAsync(options, roster, work, stdout);
            if (dry)
            {
                foreach (var (role, item) in ready)
                {
                    var agent = options.AgentFor(role) is Outcome<ResolvedAgent>.Ok { Value: var a } ? a.Name : "?";
                    stdout.WriteLine($"would start {item} as {role} via agent '{agent}'");
                }

                stdout.WriteLine($"dry run: {ready.Count} item(s) ready; nothing claimed.");
                if (options.MaxLaunches is { } cap && ready.Count > cap)
                {
                    stdout.WriteLine($"MaxLaunches {cap} would stop the run after {cap} launch(es).");
                }

                return 0;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ConsoleCancelEventHandler stop = (_, e) =>
            {
                e.Cancel = true;
                linked.Cancel();
            };
            Console.CancelKeyPress += stop;
            try
            {
                var summary = await services.GetRequiredService<RunScheduler>().RunAsync(linked.Token);
                WriteSummary(summary, stdout);
                return 0;
            }
            finally
            {
                Console.CancelKeyPress -= stop;
            }
        }
        catch (Exception e)
        {
            stderr.WriteLine($"run failed: {e.Message}");
            return 1;
        }
    }

    // The summary line, then one line per failed launch and per release that left a lease unfreed; the extra lines only when there are any.
    public static void WriteSummary(RunSummary summary, TextWriter stdout)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(stdout);
        var verb = summary.Stopped ? "stopped" : "finished";
        var escalated = summary.Escalated.Count > 0 ? ": " + string.Join(", ", summary.Escalated) : "";
        stdout.WriteLine($"run {verb}: {summary.Launched} agent(s) launched, {summary.Escalated.Count} escalated{escalated}.");
        if (summary.StoppedBy is { } cap)
        {
            stdout.WriteLine($"stopped by {cap}: ready work was left unstarted.");
        }

        foreach (var failed in summary.Failed)
        {
            stdout.WriteLine($"failed: {failed.Item}: {failed.Reason}");
        }

        foreach (var refused in summary.RefusedReleases)
        {
            stdout.WriteLine($"release refused: {refused.Item}: {string.Join(", ", refused.Codes)}");
        }
    }

    private static List<string> Problems(RunOptions options, IRunRoster roster, bool dry)
    {
        var problems = new List<string>();
        if (options.Validate() is Outcome<RunOptions>.Failed failed)
        {
            problems.AddRange(failed.Violations.Select(v => $"{v.Target}: {v.Message}"));
        }

        if (options.Roles.Count == 0)
        {
            problems.Add("Run:Roles: no role is mapped to an agent; nothing can start.");
        }

        if (problems.Count == 0)
        {
            problems.AddRange(roster.Problems().Where(p => !dry || !p.StartsWith("Cannot mint", StringComparison.Ordinal)));
        }

        return problems;
    }

    // Read-only, so nothing is written before the first launch: names every item that cannot start with its reasons,
    // and every claiming role no agent is mapped to.
    private static async Task<List<(string Role, string Item)>> PreviewAsync(RunOptions options, IRunRoster roster, IRunWork work, TextWriter stdout)
    {
        var ready = new List<(string, string)>();
        foreach (var role in options.Roles.Keys.Order(StringComparer.Ordinal))
        {
            foreach (var candidate in await work.ScanAsync(role, true, CancellationToken.None))
            {
                if (!RunPolicy.Admits(candidate, options.Filter))
                {
                    continue;
                }

                if (candidate.Ready)
                {
                    ready.Add((role, candidate.Item));
                    continue;
                }

                stdout.WriteLine($"skipped {candidate.Item} ({role}): {string.Join("; ", candidate.Reasons.Select(r => $"{r.Code}: {r.Message}"))}");
            }
        }

        foreach (var role in roster.AgentRoles().Except(options.Roles.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var waiting = (await work.ScanAsync(role, true, CancellationToken.None)).Count(c => c.Ready && RunPolicy.Admits(c, options.Filter));
            if (waiting > 0)
            {
                stdout.WriteLine($"role '{role}' has {waiting} ready item(s) but no agent mapped under Run:Roles; nothing starts for it.");
            }
        }

        if (ready.Count == 0)
        {
            stdout.WriteLine("nothing ready to start.");
        }

        return ready;
    }
}
