using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Hosting;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Viewing;

// Runs `aw view` in process on a free base port, so no test listens on the shipped port range.
internal static partial class ViewHarness
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    public static IHost Build(string[] args) => ValidateHost.CreateBuilder(args).Build();

    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public static Running Start(string[] options, int? port = null, Action<Uri>? open = null, Func<string[], IHost>? build = null, int attempts = 20)
    {
        var running = new Running();
        var opener = open is null ? running.Record : (Action<Uri>)(uri =>
        {
            open(uri);
            running.Record(uri);
        });
        running.Exit = Task.Run(() => ViewCommand.RunAsync(options, build ?? Build, running.Out, running.Err, opener, running.Stop.Token, port ?? FreePort(), attempts));
        return running;
    }

    // Waits for the address line; fails with the command's own output when the command ends first.
    public static async Task<Running> ServeAsync(string[] options, int? port = null, Action<Uri>? open = null)
    {
        var running = Start(options, port, open);
        await Task.WhenAny(running.Out.Announced, running.Exit).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        running.Out.Announced.IsCompleted.ShouldBeTrue(running.Err.ToString());
        running.Root = new Uri(running.Out.Announced.Result);
        return running;
    }

    // Windows can keep a directory in use for a moment after the process that used it has ended.
    public static void DeleteDirectory(string path, TimeSpan? limit = null, Action<string>? delete = null)
    {
        var wait = limit ?? TimeSpan.FromSeconds(30);
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                (delete ?? (directory => Directory.Delete(directory, recursive: true)))(path);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (waited.Elapsed >= wait)
                {
                    throw new IOException($"The test directory '{path}' was still in use after {wait.TotalSeconds} s: {e.Message}", e);
                }

                Thread.Sleep(100);
            }
        }
    }

    // Sends exactly this request line and Host header; HttpClient would normalise the path and the method.
    public static async Task<(int Status, string Body)> RawAsync(Uri root, string method, string target, string? host = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Deadline);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, root.Port, deadline.Token);
        var stream = client.GetStream();
        var request = $"{method} {target} HTTP/1.1\r\nHost: {host ?? root.Authority}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), deadline.Token);
        using var reply = new MemoryStream();
        await stream.CopyToAsync(reply, deadline.Token);
        var text = Encoding.UTF8.GetString(reply.ToArray());
        var body = text[(text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        return (int.Parse(text.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture), body);
    }

    // Reads the first bytes of the reply, then resets the connection while the server is still writing.
    public static async Task DropMidResponseAsync(int port, string target)
    {
        using var client = new TcpClient();
        client.ReceiveBufferSize = 1024;
        await client.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"), TestContext.Current.CancellationToken);
        await stream.ReadExactlyAsync(new byte[16], TestContext.Current.CancellationToken);
        client.LingerState = new LingerOption(true, 0);
    }

    [GeneratedRegex(@"on (http://127\.0\.0\.1:\d+/)\?url=workflow\.json")]
    private static partial Regex Address();

    public sealed class Running : IAsyncDisposable
    {
        public Output Out { get; } = new();
        public Output Err { get; } = new();
        public List<Uri> Opened { get; } = [];
        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Stop { get; } = new();
        public Task<int> Exit { get; set; } = null!;
        public Uri Root { get; set; } = null!;

        public Uri At(string relative) => new(Root, relative);

        public void Record(Uri uri)
        {
            Opened.Add(uri);
            _opened.TrySetResult();
        }

        // The command prints the address before it opens the viewer.
        public async Task<List<Uri>> OpenedAsync()
        {
            await _opened.Task.WaitAsync(Deadline, TestContext.Current.CancellationToken);
            return Opened;
        }

        public async Task<int> StopAsync()
        {
            await Stop.CancelAsync();
            return await Exit.WaitAsync(Deadline);
        }

        public async ValueTask DisposeAsync() => await StopAsync();
    }

    // A writer the test can read while the command still writes to it.
    public sealed class Output : StringWriter
    {
        private readonly TaskCompletionSource<string> _announced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _gate = new();

        public Task<string> Announced => _announced.Task;

        public override void WriteLine(string? value)
        {
            lock (_gate)
            {
                base.Write(value + Environment.NewLine);
            }

            if (value is not null && Address().Match(value) is { Success: true } match)
            {
                _announced.TrySetResult(match.Groups[1].Value);
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return base.ToString();
            }
        }

        public string[] Lines() => ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }
}
