using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Improve;
using AgentWorkflow.Core.Contracts;
using Microsoft.Extensions.Configuration;

namespace AgentWorkflow.Cli;

// `improve detect|intake|verify`: finds where work keeps bouncing, turns repeated flags into improvement items, and checks an
// applied improvement did not regress. Reads and writes through the engine's own flows under the Improve:Role identity.
public static class ImproveCommand
{
    // The verb that selects this command, centralised for the pending system rename.
    public const string Verb = "improve";

    private const string JsonFormat = "json";
    private const string TextFormat = "text";

    public static bool Matches(IReadOnlyList<string> args) => args is [Verb, ..];

    public static bool IsHelp(IReadOnlyList<string> args) => args.Skip(1).Any(a => a is "--help" or "-h" or "-?" or "help");

    public const string Usage = """
        usage: improve detect [--format text|json] [--env-file <path>]
               improve intake [--format text|json] [--env-file <path>]
               improve verify --item <id> [--format text|json] [--env-file <path>]
          detect  report bounces, escalations, loops and time in state per item; exit 1 when a threshold is crossed
          intake  group open flags by signature; at the threshold file one improvement per signature and resolve its flags
          verify  count recurrences of an applied improvement signature; exit 4 while its window is open, 1 on regression
          --item  improvement to verify (verify only)
          --format  text (default) or json
          exit: 0 ok, 1 findings, 2 usage or configuration, 3 store failure, 4 not ready, 130 interrupted
        settings: the Improve section (Improve:Role, Improve:Actor, Improve:Detect, Improve:Intake, Improve:Verify, Improve:Thresholds); see docs/configuration.md
        """;

    public static string[] Options(string[] args) => Matches(args) ? args[2..] : args;

    public static string? Subcommand(IReadOnlyList<string> args) => args.Count > 1 ? args[1] : null;

    public static async Task<int> RunAsync(
        string[] args, Func<string[], Outcome<ImproveSession>> open, TimeProvider clock, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        var kind = Kind(Subcommand(args));
        if (kind is null)
        {
            if (Subcommand(args) is { } unknown) stderr.WriteLine($"improve: unknown command '{unknown}'.");
            stderr.WriteLine(Usage);
            return (int)ImproveExit.Usage;
        }

        Outcome<ImproveSession> opened;
        try
        {
            opened = open(Options(args));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stderr.WriteLine("improve: interrupted.");
            return (int)ImproveExit.Interrupted;
        }
        catch (Exception e)
        {
            // Building the host binds the settings and loads the workflow: a failure there is the operator's to fix.
            stderr.WriteLine($"improve: configuration error: {e.Message}");
            return (int)ImproveExit.Usage;
        }

        if (!opened.IsOk) return Fail(opened.Violations, stderr);
        try
        {
            using var session = opened.Value!;
            var format = session.Config["format"] ?? TextFormat;
            if (format is not (JsonFormat or TextFormat))
            {
                stderr.WriteLine($"improve: --format must be text or json, was '{format}'.");
                return (int)ImproveExit.Usage;
            }

            var item = session.Config["item"];
            if (kind == ImproveCommandKind.Verify && string.IsNullOrWhiteSpace(item))
            {
                stderr.WriteLine("improve verify requires --item <id>.");
                stderr.WriteLine(Usage);
                return (int)ImproveExit.Usage;
            }

            var valid = session.Options.Validate(kind.Value);
            if (!valid.IsOk) return Fail(valid.Violations, stderr);
            return await Run(kind.Value, session, item, format == JsonFormat, clock.GetUtcNow(), stdout, stderr, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Only the operator's Ctrl-C is an interruption; a timeout inside the store falls through to the failure below.
            stderr.WriteLine("improve: interrupted.");
            return (int)ImproveExit.Interrupted;
        }
        catch (Exception e)
        {
            stderr.WriteLine($"improve failed: {e.Message}");
            return (int)ImproveExit.StoreFailure;
        }
    }

    private static async Task<int> Run(
        ImproveCommandKind kind, ImproveSession session, string? item, bool json, DateTimeOffset now, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        var options = session.Options;
        switch (kind)
        {
            case ImproveCommandKind.Detect:
                var detected = await Detect.RunAsync(session.Store, options.Detect, now, ct);
                if (!detected.IsOk) return Fail(detected.Violations, stderr);
                if (json) ImproveRender.Json(detected.Value!, stdout);
                else ImproveRender.Detect(detected.Value!, stdout);
                return (int)(Detect.ExceedsThresholds(detected.Value!, options.Thresholds) ? ImproveExit.Findings : ImproveExit.Ok);
            case ImproveCommandKind.Intake:
                var intake = await Intake.RunAsync(session.Store, options, now, session.Retry, ct);
                if (!intake.IsOk) return Fail(intake.Violations, stderr);
                if (json) ImproveRender.Json(intake.Value!, stdout);
                else ImproveRender.Intake(intake.Value!, stdout);
                return (int)ImproveExit.Ok;
            default:
                var verified = await Verify.RunAsync(session.Store, options, now, item!, ct);
                if (!verified.IsOk) return Fail(verified.Violations, stderr);
                if (json) ImproveRender.Json(verified.Value!, stdout);
                else ImproveRender.Verify(verified.Value!, stdout);
                return (int)verified.Value!.ExitCode;
        }
    }

    private static ImproveCommandKind? Kind(string? name) => name switch
    {
        "detect" => ImproveCommandKind.Detect,
        "intake" => ImproveCommandKind.Intake,
        "verify" => ImproveCommandKind.Verify,
        _ => null,
    };

    // Configuration problems are the operator's to fix (usage); anything else came from the store or the workflow.
    private static int Fail(IReadOnlyList<Violation> violations, TextWriter stderr)
    {
        foreach (var v in violations) stderr.WriteLine(v.Target is null ? $"improve: {v.Code}: {v.Message}" : $"improve: {v.Code}: {v.Message} ({v.Target})");
        return (int)(violations.All(ImproveOptions.IsConfig) ? ImproveExit.Usage : ImproveExit.StoreFailure);
    }
}
