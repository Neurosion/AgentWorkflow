using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// Real child processes. See Contracts/Process.cs for the full behaviour.
public sealed class ProcessCommandSource(IEnumerable<ProcessCommandDefinition> definitions) : ICommandSource
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex Placeholder = new(@"\{(\w+)\}", RegexOptions.CultureInvariant, RegexTimeout);

    public IEnumerable<CommandSpec> Specs() => (definitions ?? []).Select(ToSpec).ToList();

    private static CommandSpec ToSpec(ProcessCommandDefinition def)
    {
        var patterns = def.InputPatterns.ToDictionary(p => p.Key, p => FullMatch(p.Value));
        return new CommandSpec(def.Name, def.Effect, def.Timeout, (ctx, ct) => Run(def, patterns, ctx, ct), SideEffects: def.Effect == Effect.Writes);
    }

    private static Regex FullMatch(string pattern) =>
        new($@"\A(?:{pattern})\z", RegexOptions.CultureInvariant, RegexTimeout);

    private static async Task<Outcome<CommandResult>> Run(
        ProcessCommandDefinition def, Dictionary<string, Regex> patterns, CommandContext ctx, CancellationToken ct)
    {
        var inputs = ValidateInputs(def, patterns, ctx);
        if (!inputs.IsOk) return Outcome<CommandResult>.Fail(inputs.Violation!);

        return await RunResolved(def, BuildArgs(def.Args, inputs.Value!), ct);
    }

    // Starts the process with its arguments already expanded; the catalog source calls this after its own expansion.
    internal static async Task<Outcome<CommandResult>> RunResolved(ProcessCommandDefinition def, IReadOnlyList<string> args, CancellationToken ct)
    {
        var started = Start(def, args);
        if (!started.IsOk) return Outcome<CommandResult>.Fail(started.Violation!);

        using var process = started.Value!;
        var run = await Execute(process, def.MaxOutputBytes, ct);
        return Interpret(def, run);
    }

    private static Outcome<Dictionary<string, string>> ValidateInputs(
        ProcessCommandDefinition def, Dictionary<string, Regex> patterns, CommandContext ctx)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, regex) in patterns)
        {
            if (!ctx.Inputs.TryGetValue(name, out var raw) || raw is null)
                return Outcome<Dictionary<string, string>>.Fail("invalid-input", $"Missing input '{name}' for '{def.Name}'.");
            var text = Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "";
            if (!Matches(regex, text))
                return Outcome<Dictionary<string, string>>.Fail("invalid-input", $"Input '{name}' does not match its pattern.");
            values[name] = text;
        }
        return new Outcome<Dictionary<string, string>>.Ok(values);
    }

    // The one place `expect-output` is compiled, so the catalog's load check and the run use the same options and timeout.
    internal static Regex Expectation(string pattern) => new(pattern, RegexOptions.CultureInvariant, RegexTimeout);

    private static bool Matches(Regex regex, string text)
    {
        try { return regex.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    // Single pass so a substituted value is never rescanned for placeholders.
    internal static List<string> BuildArgs(IReadOnlyList<string> template, Dictionary<string, string> values) =>
        template.Select(arg => Placeholder.Replace(arg, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value)).ToList();

    private static Outcome<Process> Start(ProcessCommandDefinition def, IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo(def.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        if (def.WorkingDirectory is not null) info.WorkingDirectory = def.WorkingDirectory;
        foreach (var arg in args) info.ArgumentList.Add(arg);
        ApplyEnvironment(info, def.EnvAllow, def.EnvSet);

        try
        {
            var process = Process.Start(info)!;
            process.StandardInput.Close();
            return new Outcome<Process>.Ok(process);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return Outcome<Process>.Fail("spawn-failed", $"Cannot start '{def.Executable}': {e.Message}");
        }
    }

    private static void ApplyEnvironment(ProcessStartInfo info, IReadOnlyList<string>? allow, IReadOnlyDictionary<string, string>? set)
    {
        info.Environment.Clear();
        foreach (var name in allow ?? [])
            if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
        foreach (var (name, value) in set ?? new Dictionary<string, string>()) info.Environment[name] = value;
    }

    private sealed record Captured(byte[] Bytes, bool Overflowed);

    private sealed record RunResult(int ExitCode, Captured Stdout, string Stderr);

    private static async Task<RunResult> Execute(Process process, int maxBytes, CancellationToken ct)
    {
        var stdout = ReadCapped(process.StandardOutput.BaseStream, maxBytes, () => KillTree(process));
        var stderr = ReadCapped(process.StandardError.BaseStream, maxBytes, () => { });
        try
        {
            await process.WaitForExitAsync(ct);
            // Pipes close once the whole tree is gone; bounded by ct so an escaped grandchild cannot hang us.
            await Task.WhenAll(stdout, stderr).WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            await WaitQuietly(process, stdout, stderr);
            throw;
        }
        return new RunResult(process.ExitCode, await stdout, Encoding.UTF8.GetString((await stderr).Bytes));
    }

    private static async Task<Captured> ReadCapped(Stream stream, int maxBytes, Action onOverflow)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var overflowed = false;
        int read;
        while ((read = await ReadSafe(stream, chunk)) > 0)
        {
            if (overflowed) continue;
            var room = maxBytes - (int)buffer.Length;
            buffer.Write(chunk, 0, Math.Min(read, room));
            if (read <= room) continue;
            overflowed = true;
            onOverflow();
        }
        return new Captured(buffer.ToArray(), overflowed);
    }

    private static async Task<int> ReadSafe(Stream stream, byte[] chunk)
    {
        try { return await stream.ReadAsync(chunk); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { return 0; }
    }

    private static void KillTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
    }

    // Root exit alone does not mean the tree is gone: a descendant (a check's shell, its sleep) can still hold the working directory. The pipes reach EOF only once every holder has exited, so wait for them too.
    private static async Task WaitQuietly(Process process, Task<Captured> stdout, Task<Captured> stderr)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(cts.Token);
            await Task.WhenAll(stdout, stderr).WaitAsync(cts.Token);
        }
        catch (OperationCanceledException) { }
    }

    private static Outcome<CommandResult> Interpret(ProcessCommandDefinition def, RunResult run)
    {
        if (run.Stdout.Overflowed)
            return Outcome<CommandResult>.Fail("output-too-large", $"'{def.Name}' wrote more than {def.MaxOutputBytes} bytes to stdout." + MatchedLines(def, run));
        var text = Encoding.UTF8.GetString(run.Stdout.Bytes);
        if (def.RejectOutput is { } rejection && Rejected(def, rejection, run.ExitCode, text) is { } rejected) return rejected;
        if (!def.OkExitCodes.Contains(run.ExitCode))
            return Outcome<CommandResult>.Fail("command-failed", $"'{def.Name}' exited with code {run.ExitCode}. stderr: {Tail(run.Stderr)} stdout: {Tail(Encoding.UTF8.GetString(run.Stdout.Bytes))}" + MatchedLines(def, run));

        if (def.ExpectOutput is { } expected && !Matches(Expectation(expected), text))
            return Outcome<CommandResult>.Fail("command-failed", $"'{def.Name}' exited with code {run.ExitCode} but its output has no match for expect-output '{expected}'. stdout: {Tail(text)}" + MatchedLines(def, run));

        return def.ProducesJson ? ParseJson(def.Name, text) : new Outcome<CommandResult>.Ok(new CommandResult(text.Trim()));
    }

    // Null when the output is clean; a match, or a match that times out, fails the command.
    private static Outcome<CommandResult>? Rejected(ProcessCommandDefinition def, OutputRejection rejection, int exitCode, string text)
    {
        try
        {
            var found = Expectation(rejection.Pattern).Matches(text).Select(m => m.Value).ToList();
            if (found.Count == 0) return null;
            return Outcome<CommandResult>.Fail("command-failed",
                $"'{def.Name}' exited with code {exitCode} but its output matches reject-output: {rejection.Message} Found: {Tail(string.Join("; ", found))}");
        }
        catch (RegexMatchTimeoutException)
        {
            return Outcome<CommandResult>.Fail("command-failed", $"'{def.Name}' reject-output check on its output timed out.");
        }
    }

    private const int ReportedLines = 20;
    private const int ReportedLineChars = 300;

    // ` matched: l1 | l2 ...`: the first ReportedLines lines of stdout then stderr that match `report-lines`, so a failure names its cause even when the 1 KiB tail does not reach it. Empty when unset or nothing matches.
    private static string MatchedLines(ProcessCommandDefinition def, RunResult run)
    {
        if (def.ReportLines is not { } pattern) return "";
        var regex = Expectation(pattern);
        var lines = new List<string>();
        var all = Encoding.UTF8.GetString(run.Stdout.Bytes) + "\n" + run.Stderr;
        try
        {
            foreach (var line in all.Split('\n').Select(l => l.TrimEnd()))
            {
                if (lines.Count == ReportedLines) break;
                if (line.Length > 0 && regex.IsMatch(line)) lines.Add(line.Length <= ReportedLineChars ? line : line[..ReportedLineChars]);
            }
        }
        catch (RegexMatchTimeoutException) { }
        return lines.Count == 0 ? "" : " matched: " + string.Join(" | ", lines);
    }

    private const int TailChars = 1024;

    // Last TailChars of the trimmed text: the failure reason is usually at the end, and a message must stay small.
    private static string Tail(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= TailChars) return trimmed;
        var start = trimmed.Length - TailChars;
        if (char.IsLowSurrogate(trimmed[start])) start++;
        return "..." + trimmed[start..];
    }

    private static Outcome<CommandResult> ParseJson(string name, string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return new Outcome<CommandResult>.Ok(new CommandResult(Map(doc.RootElement)));
        }
        catch (JsonException e)
        {
            return Outcome<CommandResult>.Fail("invalid-output", $"'{name}' stdout is not one JSON value: {e.Message}");
        }
    }

    private static object? Map(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Map(p.Value), StringComparer.Ordinal),
        JsonValueKind.Array => e.EnumerateArray().Select(Map).ToList(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? (object)l : e.GetDouble(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
