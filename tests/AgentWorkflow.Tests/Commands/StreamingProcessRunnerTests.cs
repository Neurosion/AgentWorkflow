using System.Diagnostics;
using AgentWorkflow.Application.Commands;
using Shouldly;

namespace AgentWorkflow.Tests.Commands;

// PowerShell 7 is the scripted child: the repo's dev and CI hosts all have it, and it can echo stdin and spawn grandchildren.
public class StreamingProcessRunnerTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    internal static readonly IReadOnlyList<EnvVar> PassThrough = [new("PATH", null, null), new("SystemRoot", null, null), new("HOME", null, null)];

    internal static CommandInvocation Pwsh(string script, TimeSpan? timeout = null, int max = 4000, IReadOnlyList<EnvVar>? env = null) =>
        new("pwsh", ["-NoProfile", "-NonInteractive", "-Command", script], null, timeout ?? TimeSpan.FromSeconds(60), max, env ?? PassThrough);

    private static async Task<List<ProcessLine>> Drain(IStreamingProcess process)
    {
        var lines = new List<ProcessLine>();
        await foreach (var line in process.Lines.WithCancellation(Ct))
        {
            lines.Add(line);
        }

        return lines;
    }

    [Fact]
    public async Task Lines_arrive_while_the_child_is_still_running()
    {
        await using var process = new StreamingProcessRunner().Start(Pwsh("'first'; Start-Sleep -Seconds 30"), Ct);

        var first = await process.Lines.FirstAsync(Ct);

        first.ShouldBe(new ProcessLine(StreamKind.Output, "first"));
        process.Completion.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task Stdout_and_stderr_lines_are_tagged_and_the_exit_code_returned()
    {
        await using var process = new StreamingProcessRunner().Start(Pwsh("[Console]::Out.WriteLine('out'); [Console]::Error.WriteLine('err'); exit 3"), Ct);

        var lines = await Drain(process);
        var exit = await process.Completion;

        lines.ShouldBe([new(StreamKind.Output, "out"), new(StreamKind.Error, "err")], ignoreOrder: true);
        exit.ShouldBe(new StreamedExit(3, false, false));
    }

    [Fact]
    public async Task Stdin_written_by_the_caller_reaches_the_child_and_closing_it_ends_the_child()
    {
        await using var process = new StreamingProcessRunner().Start(Pwsh("while (($l = [Console]::In.ReadLine()) -ne $null) { 'echo:' + $l }"), Ct);

        await process.WriteLineAsync("hello", Ct);
        (await process.Lines.FirstAsync(Ct)).ShouldBe(new ProcessLine(StreamKind.Output, "echo:hello"));
        await process.WriteLineAsync("again", Ct);
        (await process.Lines.FirstAsync(Ct)).ShouldBe(new ProcessLine(StreamKind.Output, "echo:again"));
        process.CloseInput();

        (await process.Completion).ExitCode.ShouldBe(0);
    }

    [Fact]
    public async Task Only_allowlisted_env_reaches_the_child()
    {
        Environment.SetEnvironmentVariable("AW_STREAM_SECRET", "hunter2");
        Environment.SetEnvironmentVariable("AW_STREAM_SOURCE", "from-server");
        var env = PassThrough.Concat([new EnvVar("AW_LITERAL", "lit", null), new EnvVar("AW_REMAPPED", null, "AW_STREAM_SOURCE")]).ToList();
        await using var process = new StreamingProcessRunner().Start(
            Pwsh("\"[$env:AW_STREAM_SECRET][$env:AW_LITERAL][$env:AW_REMAPPED]\"", env: env), Ct);

        (await Drain(process)).ShouldBe([new(StreamKind.Output, "[][lit][from-server]")]);
    }

    [Fact]
    public async Task A_line_longer_than_MaxOutput_is_cut()
    {
        await using var process = new StreamingProcessRunner().Start(Pwsh("'x' * 100", max: 10), Ct);

        (await Drain(process)).ShouldBe([new(StreamKind.Output, new string('x', 10))]);
    }

    [Fact]
    public async Task A_missing_executable_completes_with_a_start_error_instead_of_throwing()
    {
        await using var process = new StreamingProcessRunner().Start(Pwsh("1") with { Executable = "no-such-exe-xyz" }, Ct);

        var exit = await process.Completion;

        exit.ExitCode.ShouldBe(-1);
        exit.StartError.ShouldNotBeNull().ShouldContain("Could not start");
        (await Drain(process)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_child_past_its_deadline_is_killed_and_reported_timed_out()
    {
        await using var process = new StreamingProcessRunner().Start(Pwsh("Start-Sleep -Seconds 60", TimeSpan.FromMilliseconds(500)), Ct);

        (await process.Completion.WaitAsync(TimeSpan.FromSeconds(90), Ct)).ShouldBe(new StreamedExit(-1, true, false));
    }

    [Fact]
    public async Task Cancelling_kills_the_child_and_reports_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        await using var process = new StreamingProcessRunner().Start(Pwsh("'up'; Start-Sleep -Seconds 60"), cancel.Token);
        await process.Lines.FirstAsync(Ct);

        await cancel.CancelAsync();

        (await process.Completion.WaitAsync(TimeSpan.FromSeconds(90), Ct)).Cancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task Cancelling_kills_grandchildren_too()
    {
        using var cancel = new CancellationTokenSource();
        await using var process = new StreamingProcessRunner().Start(
            Pwsh("$p = Start-Process pwsh -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 60' -PassThru; $p.Id; Start-Sleep -Seconds 60"), cancel.Token);
        var grandchild = Process.GetProcessById(int.Parse((await process.Lines.FirstAsync(Ct)).Text));

        await cancel.CancelAsync();
        await process.Completion.WaitAsync(TimeSpan.FromSeconds(90), Ct);

        await grandchild.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct);
        grandchild.HasExited.ShouldBeTrue();
    }

    [Fact]
    public async Task Disposing_a_running_child_kills_it()
    {
        var process = new StreamingProcessRunner().Start(Pwsh("'up'; Start-Sleep -Seconds 60"), Ct);
        await process.Lines.FirstAsync(Ct);

        await process.DisposeAsync();

        process.Completion.IsCompleted.ShouldBeTrue();
    }

    private const string Flood = "1..5000 | ForEach-Object { \"line$_\" }; Start-Sleep -Seconds 60";

    [Fact]
    public async Task Disposing_with_more_unread_lines_than_the_buffer_holds_still_completes()
    {
        var process = new StreamingProcessRunner().Start(Pwsh(Flood), Ct);
        await Task.Delay(TimeSpan.FromSeconds(4), Ct);

        await process.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);

        process.Completion.IsCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task Cancelling_with_more_unread_lines_than_the_buffer_holds_still_completes()
    {
        using var cancel = new CancellationTokenSource();
        await using var process = new StreamingProcessRunner().Start(Pwsh(Flood), cancel.Token);
        await Task.Delay(TimeSpan.FromSeconds(4), Ct);

        await cancel.CancelAsync();

        (await process.Completion.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Cancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task A_deadline_with_more_unread_lines_than_the_buffer_holds_still_completes()
    {
        await using var process = new StreamingProcessRunner().Start(Pwsh(Flood, TimeSpan.FromSeconds(4)), Ct);

        (await process.Completion.WaitAsync(TimeSpan.FromSeconds(30), Ct)).TimedOut.ShouldBeTrue();
    }

    [Fact]
    public async Task Completion_does_not_wait_for_a_grandchild_that_outlives_the_child_and_holds_its_pipes()
    {
        // -NoNewWindow makes the grandchild inherit the child's stdout/stderr pipes.
        // One pwsh startup (the child's) must fit the wait on a loaded runner; the grandchild outlives the wait, so waiting on its pipes would time out.
        await using var process = new StreamingProcessRunner().Start(
            Pwsh("Start-Process pwsh -NoNewWindow -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 90'; 'done'"), Ct);

        var exit = await process.Completion.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        exit.ExitCode.ShouldBe(0);
    }
}
