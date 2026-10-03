using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AgentWorkflow.Application.Commands;

namespace AgentWorkflow.Infrastructure.Commands;

// Argument list, never a shell string. The child starts with an empty environment plus the allowlisted names,
// so server secrets (the token key, vault API key) never reach a command.
public sealed class ProcessCommandRunner : ICommandRunner
{
    public bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    public async Task<CommandResult> RunAsync(CommandInvocation invocation, CancellationToken ct)
    {
        var info = new ProcessStartInfo(invocation.Executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (invocation.WorkingDirectory is not null)
        {
            info.WorkingDirectory = invocation.WorkingDirectory;
        }

        foreach (var arg in invocation.Args)
        {
            info.ArgumentList.Add(arg);
        }

        info.Environment.Clear();
        foreach (var variable in invocation.Env)
        {
            if ((variable.Value ?? Environment.GetEnvironmentVariable(variable.From ?? variable.Name)) is { } value)
            {
                info.Environment[variable.Name] = value;
            }
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("Process did not start.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or DirectoryNotFoundException)
        {
            return new(-1, $"Could not start '{invocation.Executable}': {ex.Message}", false);
        }

        using (process)
        {
            process.StandardInput.Close();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(invocation.Timeout);
            var output = Tail.ReadAsync(process.StandardOutput, invocation.MaxOutput);
            var error = Tail.ReadAsync(process.StandardError, invocation.MaxOutput);
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                return new(-1, Join(await output, await error, invocation.MaxOutput), true);
            }

            return new(process.ExitCode, Join(await output, await error, invocation.MaxOutput), false);
        }
    }

    private static string Join(string output, string error, int max)
    {
        var all = string.Join('\n', new[] { output, error }.Where(s => s.Length > 0));
        return all.Length <= max ? all : all[^max..];
    }

    // Reads to the end but keeps only the last `max` characters, so a chatty command can't grow memory.
    private static class Tail
    {
        public static async Task<string> ReadAsync(StreamReader reader, int max)
        {
            var buffer = new char[4096];
            var kept = new StringBuilder();
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                kept.Append(buffer, 0, read);
                if (kept.Length > max * 2)
                {
                    kept.Remove(0, kept.Length - max);
                }
            }

            return kept.Length <= max ? kept.ToString().Trim() : kept.ToString(kept.Length - max, max).Trim();
        }
    }
}
