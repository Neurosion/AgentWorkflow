using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;

namespace AgentWorkflow.Application.Commands;

// Streaming counterpart of ProcessCommandRunner: same start rules (argument list, empty environment plus the
// allowlist), but output is delivered line by line and stdin stays open for the caller.
public sealed class StreamingProcessRunner : IStreamingCommandRunner
{
    public IStreamingProcess Start(CommandInvocation invocation, CancellationToken ct)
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

        try
        {
            var process = Process.Start(info) ?? throw new InvalidOperationException("Process did not start.");
            return new Running(process, invocation, ct);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or DirectoryNotFoundException)
        {
            return new Failed($"Could not start '{invocation.Executable}': {ex.Message}");
        }
    }

    private sealed class Failed(string error) : IStreamingProcess
    {
        public IAsyncEnumerable<ProcessLine> Lines => AsyncEnumerable.Empty<ProcessLine>();

        public Task<StreamedExit> Completion { get; } = Task.FromResult(new StreamedExit(-1, false, false, error));

        public Task WriteLineAsync(string text, CancellationToken ct) => Task.CompletedTask;

        public void CloseInput()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Running : IStreamingProcess
    {
        private readonly Process process;
        private readonly Channel<ProcessLine> lines = Channel.CreateBounded<ProcessLine>(1024);
        private readonly CancellationTokenSource stop;
        private readonly CancellationTokenSource deadline;
        private readonly CancellationToken caller;
        private static readonly TimeSpan PipeGrace = TimeSpan.FromSeconds(2);

        private int killed;

        public Running(Process process, CommandInvocation invocation, CancellationToken caller)
        {
            this.process = process;
            this.caller = caller;
            ProcessTreeGuard.Watch(process);
            deadline = new CancellationTokenSource(invocation.Timeout);
            stop = CancellationTokenSource.CreateLinkedTokenSource(caller, deadline.Token);
            stop.Token.Register(KillTree);
            Completion = Supervise(invocation.MaxOutput);
        }

        public IAsyncEnumerable<ProcessLine> Lines => lines.Reader.ReadAllAsync();

        public Task<StreamedExit> Completion { get; }

        public async Task WriteLineAsync(string text, CancellationToken ct)
        {
            try
            {
                await process.StandardInput.WriteLineAsync(text.AsMemory(), ct).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Child closed its stdin or exited; the exit is reported through Completion.
            }
        }

        public void CloseInput()
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // Already closed.
            }
        }

        public async ValueTask DisposeAsync()
        {
            KillTree();
            try
            {
                await Completion.ConfigureAwait(false);
            }
            finally
            {
                stop.Dispose();
                deadline.Dispose();
            }
        }

        private async Task<StreamedExit> Supervise(int max)
        {
            var readers = Task.WhenAll(Pump(process.StandardOutput, StreamKind.Output, max), Pump(process.StandardError, StreamKind.Error, max));
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                // A descendant that outlived the child can hold the pipes open; do not wait on them for ever.
                await Task.WhenAny(readers, Task.Delay(PipeGrace)).ConfigureAwait(false);
                var timedOut = deadline.IsCancellationRequested && !caller.IsCancellationRequested;
                return new(timedOut ? -1 : process.ExitCode, timedOut, caller.IsCancellationRequested);
            }
            finally
            {
                lines.Writer.TryComplete();
                ProcessTreeGuard.Forget(process);
                process.Dispose();
            }
        }

        // Once stopped the caller may never read again: keep draining the pipe (so the child cannot block) but drop lines.
        private async Task Pump(StreamReader reader, StreamKind kind, int max)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (!stop.IsCancellationRequested)
                    {
                        await lines.Writer.WriteAsync(new(kind, line.Length <= max ? line : line[..max]), stop.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException or ObjectDisposedException or IOException)
            {
                // Stopped, or the process was disposed under a descendant-held pipe.
            }
        }

        private void KillTree()
        {
            if (Interlocked.Exchange(ref killed, 1) == 1)
            {
                return;
            }

            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Tree kill can fail part-way when a descendant exits mid-walk; still take down the root.
                try
                {
                    process.Kill();
                }
                catch (Exception inner) when (inner is InvalidOperationException or Win32Exception)
                {
                    // Already exited.
                }
            }
        }
    }
}
