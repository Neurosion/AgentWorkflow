using System.Text;
using AgentWorkflow.Application.Telemetry;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// Every decoded call leaves one metadata record, sizes included, never the token.
public sealed class CallLoggingTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "awf-calllog-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_call_is_logged_with_identity_item_and_sizes()
    {
        var config = TestServer.Config();
        config["CallLog:Enabled"] = "true";
        config["CallLog:Path"] = _folder;
        config["Server:Profile"] = "operator";
        await using var server = await TestServer.StartAsync("human", "actor-7", config: config);

        var result = await server.CallAsync("get_role_tools");

        var record = server.Services.GetService(typeof(ICallLogReader)).ShouldBeAssignableTo<ICallLogReader>()!
            .Read(DateTimeOffset.UtcNow.AddMinutes(-1)).ShouldHaveSingleItem();
        (record.Tool, record.Role, record.Actor, record.Workflow).ShouldBe(("get_role_tools", "human", "actor-7", "default"));
        record.IsError.ShouldBe(result.IsError == true);
        record.TextBytes.ShouldBeGreaterThan(0);
        File.ReadAllText(Directory.GetFiles(_folder).Single()).ShouldNotContain("eyJ");
    }

    // A success payload is logged once: text bytes equal the one text block, no structured copy.
    [Fact]
    public async Task A_success_is_logged_as_one_copy_of_its_payload()
    {
        var config = TestServer.Config();
        config["CallLog:Enabled"] = "true";
        config["CallLog:Path"] = _folder;
        config["Server:Profile"] = "operator";
        await using var server = await TestServer.StartAsync("human", "actor-7", config: config);

        var result = await server.CallAsync("get_role_tools");

        result.IsError.ShouldNotBe(true);
        var record = server.Services.GetService(typeof(ICallLogReader)).ShouldBeAssignableTo<ICallLogReader>()!
            .Read(DateTimeOffset.UtcNow.AddMinutes(-1)).ShouldHaveSingleItem();
        record.TextBytes.ShouldBe(Encoding.UTF8.GetByteCount(result.Content.OfType<TextContentBlock>().Single().Text));
        record.StructuredBytes.ShouldBe(0);
        record.ResponseBytes.ShouldBe(record.TextBytes);
    }

    [Fact]
    public async Task A_disabled_log_writes_nothing()
    {
        var config = TestServer.Config();
        config["CallLog:Path"] = _folder;
        config["Server:Profile"] = "operator";
        await using var server = await TestServer.StartAsync("human", config: config);

        await server.CallAsync("get_role_tools");

        Directory.Exists(_folder).ShouldBeFalse();
    }
}
