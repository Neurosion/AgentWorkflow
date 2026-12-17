using AgentWorkflow.Cli.Agents.Run;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents.Run;

// The stop flag is a file named by Run:Stop:File.
public sealed class FileStopSignalTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "awf-stop-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void The_flag_is_requested_once_the_file_exists_and_clears_when_it_is_removed()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "stop");
        var signal = new FileStopSignal(path);

        signal.Requested.ShouldBeFalse();
        File.WriteAllText(path, "");
        signal.Requested.ShouldBeTrue();
        File.Delete(path);
        signal.Requested.ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void No_configured_file_means_no_stop_request(string? path)
    {
        new FileStopSignal(path).Requested.ShouldBeFalse();
    }

    [Fact]
    public void Checking_the_flag_never_creates_it()
    {
        var path = Path.Combine(_folder, "stop");

        _ = new FileStopSignal(path).Requested;

        Directory.Exists(_folder).ShouldBeFalse();
    }
}
