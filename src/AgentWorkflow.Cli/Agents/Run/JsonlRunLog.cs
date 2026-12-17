using System.Text;
using System.Text.Json;
using AgentWorkflow.Cli.Orchestration.Policy;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Application.Files;

namespace AgentWorkflow.Cli.Agents.Run;

// One JSON line per launch, appended through SharedAppend so concurrent runs and instances neither interleave nor lose
// lines: Windows appends atomically through the OS; elsewhere a per-file, same-user, machine-wide lock is waited on
// for a bounded time, and a timeout is reported as StoreUnavailable, never dropped silently. Holds item, role,
// agent, attempt, usage, transcript path and outcome; RunRecord has no credential, so none can be written. Readers
// skip lines they cannot parse. This is launcher operating state, not workflow state: deleting it loses audit and
// restart counters only.
public sealed class JsonlRunLog : IRunLog
{
    private const string Unknown = "unknown";
    private readonly string _path;
    private readonly TimeSpan _lockWait;

    public JsonlRunLog(string path)
        : this(path, TimeSpan.FromSeconds(5))
    {
    }

    internal JsonlRunLog(string path, TimeSpan lockWait)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _lockWait = lockWait;
    }

    // Synchronous: the non-Windows append lock is a mutex, which must be released on the thread that took it.
    public Task<Violation?> AppendAsync(RunRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<Violation?>(ct);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var line = Encoding.UTF8.GetBytes(Serialize(record) + "\n");
            return Task.FromResult(SharedAppend.TryAppend(_path, line, _lockWait)
                ? null
                : new Violation(ViolationCode.StoreUnavailable, $"Run log '{_path}' could not be written: lock wait exceeded", _path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult<Violation?>(new Violation(ViolationCode.StoreUnavailable, $"Run log '{_path}' could not be written: {e.Message}", _path));
        }
    }

    // Replays the log in order. Mirrors the scheduler: progress or an escalation resets an item, an operator stop leaves it alone,
    // anything else spends a retry. A lease-lost stop also reads as "stopped", so a restart may under-count it by one.
    public async Task<Outcome<IReadOnlyDictionary<string, int>>> ReadAttemptsAsync(CancellationToken ct)
    {
        if (!File.Exists(_path))
        {
            return Outcome.Fail<IReadOnlyDictionary<string, int>>(new Violation(ViolationCode.NotFound, $"Run log '{_path}' does not exist.", _path));
        }

        var attempts = new Dictionary<string, int>();
        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.Asynchronous);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (Parse(line) is not var (item, outcome, exit))
                {
                    continue;
                }

                var current = attempts.GetValueOrDefault(item);
                attempts[item] = exit == Name(ExitKind.Stopped) ? current
                    : outcome is var o && (o == Name(Attempt.Advanced) || o == Name(Attempt.Escalated)) ? 0
                    : current + 1;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Outcome.Fail<IReadOnlyDictionary<string, int>>(new Violation(ViolationCode.StoreUnavailable, $"Run log '{_path}' could not be read: {e.Message}", _path));
        }

        return Outcome.Ok<IReadOnlyDictionary<string, int>>(attempts);
    }

    private static string Name<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static string Serialize(RunRecord r)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("item", r.Item);
            w.WriteString("role", r.Role);
            w.WriteString("agent", r.Agent);
            w.WriteString("actor", r.Actor);
            w.WriteNumber("attempt", r.AttemptNumber);
            w.WriteString("startedAt", r.StartedAt);
            w.WriteString("endedAt", r.EndedAt);
            w.WriteString("outcome", Name(r.Outcome));
            w.WriteString("exit", Name(r.Exit.Kind));
            if (r.Exit.Cap is { } cap)
            {
                w.WriteString("cap", Name(cap));
            }
            else
            {
                w.WriteNull("cap");
            }

            if (r.Exit.Tokens is { } tokens)
            {
                w.WriteNumber("tokens", tokens);
            }
            else
            {
                w.WriteString("tokens", Unknown);
            }

            if (r.Exit.Turns is { } turns)
            {
                w.WriteNumber("turns", turns);
            }
            else
            {
                w.WriteString("turns", Unknown);
            }

            if (r.Exit.StopReason is { } stopReason)
            {
                w.WriteString("stopReason", stopReason);
            }

            if (r.Exit.PromptChars is { } promptChars)
            {
                w.WriteNumber("promptChars", promptChars);
            }

            if (r.Exit.Usage is { } usage)
            {
                WriteIfReported(w, "input", usage.Input);
                WriteIfReported(w, "output", usage.Output);
                WriteIfReported(w, "cacheCreation", usage.CacheCreation);
                WriteIfReported(w, "cacheRead", usage.CacheRead);
            }

            w.WriteString("transcript", r.Exit.Transcript);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteIfReported(Utf8JsonWriter w, string name, long? value)
    {
        if (value is { } v)
        {
            w.WriteNumber(name, v);
        }
    }

    private static (string Item, string Outcome, string Exit)? Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("outcome", out var outcome) || outcome.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var exit = root.TryGetProperty("exit", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString()! : "";
            return (item.GetString()!, outcome.GetString()!, exit);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
