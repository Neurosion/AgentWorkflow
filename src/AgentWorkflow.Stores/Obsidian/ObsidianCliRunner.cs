using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

using AgentWorkflow.Core.Contracts;

[assembly: InternalsVisibleTo("AgentWorkflow.Stores.Tests")]
// The server eval-count tests share the store tests' Jint runner, which reads the note codec.
[assembly: InternalsVisibleTo("AgentWorkflow.Tests")]

namespace AgentWorkflow.Stores.Obsidian;

// IObsidianRunner over `obsidian eval code=<js>`. Exit code is ignored (always 0); stdout alone carries the result.
// Obsidian 1.14.4's console CLI drops the `code=` argument once it passes roughly 4100 chars (about 4000 passes, 4300 fails; no quote or
// character involved) and the app then throws a JavaScript error dialog in its main process. Code over InlineLimit therefore goes through a
// file in ScriptDir: the argument is a short loader that reads and evals it, so no long argument reaches the CLI. The file is deleted
// after every call (success, failure, cancel); the first long eval of a runner also sweeps files an earlier killed process left behind.
// Timeout: `timeout` when given (tests), else ObsidianStoreOptions.TimeoutSeconds.
public sealed class ObsidianCliRunner(ObsidianStoreOptions options, TimeSpan? timeout = null) : IObsidianRunner
{
    internal const int InlineLimit = 2000;

    internal static readonly TimeSpan SweepAge = TimeSpan.FromHours(1);
    internal const string ScriptPattern = "aw-eval-*.js";

    private readonly string _scriptDir = options.ScriptDir ?? ObsidianStoreModule.DefaultScriptDir;
    private int _swept;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(options.TimeoutSeconds);

    // Test seam: PATH lookup of options.Command.
    internal Func<string, ResolvedCommand> Resolver { get; init; } = ObsidianCommandResolver.ForCurrentProcess;

    // Told how long each call waited for the vault's CLI gate (ObsidianCliGate); the host's telemetry seam, null = not reported.
    public Action<TimeSpan>? OnGateWait { get; init; }

    public async Task<Outcome<string>> Eval(string code, CancellationToken ct = default)
    {
        await Trace(code);
        if (code.Length <= InlineLimit)
            return await RunCli(code, ct);

        if (Interlocked.Exchange(ref _swept, 1) == 0)
            ScriptFiles.Sweep(_scriptDir, ScriptPattern + "*", SweepAge);
        string file;
        try
        {
            file = await ScriptFiles.Write(_scriptDir, $"aw-eval-{Guid.NewGuid():N}.js", code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Outcome<string>.Fail("obsidian-unavailable", $"cannot write the script file: {ex.Message}");
        }
        try
        {
            return await RunCli($"(0,eval)(require('fs').readFileSync({JsonSerializer.Serialize(file.Replace('\\', '/'))},'utf8'))", ct);
        }
        finally
        {
            ScriptFiles.Delete(file);
        }
    }

    // One CLI call at a time per vault (see ObsidianCliGate); the timeout covers the call, not the wait.
    private async Task<Outcome<string>> RunCli(string code, CancellationToken ct)
    {
        IAsyncDisposable gate;
        var waiting = Stopwatch.GetTimestamp();
        try
        {
            gate = await ObsidianCliGate.Enter(options.Vault, ct);
            OnGateWait?.Invoke(Stopwatch.GetElapsedTime(waiting));
        }
        catch (OperationCanceledException)
        {
            var cancelled = Outcome<string>.Fail("obsidian-unavailable", "cancelled while waiting for another Obsidian call");
            return cancelled;
        }

        await using (gate)
        {
            var result = await RunProcess(code, ct);
            return result;
        }
    }

    private async Task<Outcome<string>> RunProcess(string code, CancellationToken ct)
    {
        var resolved = Resolver(options.Command);
        var psi = new ProcessStartInfo(resolved.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        // vault=<name> precedes the command; unset leaves the CLI on its active vault.
        if (!string.IsNullOrWhiteSpace(options.Vault))
            psi.ArgumentList.Add("vault=" + options.Vault);
        psi.ArgumentList.Add("eval");
        psi.ArgumentList.Add("code=" + code);

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                return Outcome<string>.Fail("obsidian-unavailable", "process did not start");
        }
        catch (Win32Exception ex)
        {
            return Outcome<string>.Fail("obsidian-unavailable", $"cannot start '{options.Command}': {ex.Message}");
        }

        // The child must not share the server's stdin (the MCP stdio pipe); a console CLI would wait on it.
        process.StandardInput.Close();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            var parsed = Parse(await stdout);
            return resolved.ExeOnly && parsed.Violation is { } v
                ? Outcome<string>.Fail(ObsidianCommandResolver.ExplainBlank(v))
                : parsed;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            return Outcome<string>.Fail("obsidian-unavailable",
                ct.IsCancellationRequested ? "cancelled" : $"timed out after {_timeout}");
        }
        finally
        {
            _ = stderr.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    // Opt-in debug capture (Obsidian:TraceEvalDir): one file per call holding the exact code argument. Never fails the call.
    private async Task Trace(string code)
    {
        if (string.IsNullOrWhiteSpace(options.TraceEvalDir)) return;
        try { await ScriptFiles.Write(options.TraceEvalDir, $"eval-{DateTime.UtcNow:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}.js", code); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    internal static Outcome<string> Parse(string stdout)
    {
        var text = stdout.EndsWith("\r\n", StringComparison.Ordinal) ? stdout[..^2]
            : stdout.EndsWith('\n') ? stdout[..^1]
            : stdout;
        // Current Obsidian builds print a blank line before the result; text lines (a banner) are still rejected.
        text = text.TrimStart('\r', '\n');
        if (string.IsNullOrWhiteSpace(text))
            return Outcome<string>.Fail("obsidian-no-output", "obsidian eval printed nothing");
        if (text.StartsWith("=> ", StringComparison.Ordinal))
            return new Outcome<string>.Ok(text[3..]);
        if (text.StartsWith("Error: ", StringComparison.Ordinal))
            return Outcome<string>.Fail("obsidian-error", text[7..]);
        return Outcome<string>.Fail("obsidian-error", text);
    }
}
