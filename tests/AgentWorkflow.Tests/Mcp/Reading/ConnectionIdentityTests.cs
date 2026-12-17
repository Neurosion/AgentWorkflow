using AgentWorkflow.Core.Contracts;
using System.Collections.Concurrent;
using System.Text.Json;
using AgentWorkflow.Application.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Reading;

// The server's credential is the caller's identity; agents never see or pass a token.
public sealed class ConnectionIdentityTests
{
    private static string Violation(CallToolResult result, string property) =>
        TestServer.Json(result).GetProperty("violations").EnumerateArray().Single().GetProperty(property).GetString()!;

    [Fact]
    public async Task No_listed_tool_declares_a_token()
    {
        await using var server = await TestServer.StartConnectedAsync("dev");

        var tools = (await server.Client.ListToolsAsync(new ListToolsRequestParams(), TestContext.Current.CancellationToken)).Tools;

        tools.ShouldNotBeEmpty();
        tools.ShouldAllBe(t => !t.InputSchema.GetRawText().Contains("\"token\""));
    }

    [Fact]
    public async Task A_call_without_a_token_runs_as_the_credentials_role()
    {
        await using var operatorServer = await TestServer.StartConnectedAsync("human", operatorProfile: true);
        await using var agentRoleServer = await TestServer.StartConnectedAsync("dev", operatorProfile: true);

        var allowed = await operatorServer.CallAsync("get_role_tools");
        var denied = await agentRoleServer.CallAsync("get_role_tools");

        allowed.IsError.ShouldNotBe(true);
        Violation(denied, "code").ShouldBe("role-denied");
    }

    [Fact]
    public async Task A_tool_outside_the_credentials_role_is_still_refused()
    {
        await using var server = await TestServer.StartConnectedAsync("dev");

        var result = await server.CallAsync("assign", new() { ["item"] = "PROJ-1", ["role"] = "dev", ["actor"] = "dev-2" });

        Violation(result, "code").ShouldBe("role-denied");
    }

    [Fact]
    public async Task A_stray_token_is_ignored_and_flagged_in_the_call_log()
    {
        var log = Substitute.For<ICallLog>();
        await using var server = await TestServer.StartConnectedAsync("human", operatorProfile: true, replace: s => s.AddSingleton(log));

        var result = await server.CallAsync("get_role_tools", new() { ["token"] = TestTokens.Mint("default", "pm", "pm-1") });

        result.IsError.ShouldNotBe(true);
        log.Received(1).Record(Arg.Is<CallRecord>(r => r.StrayIdentity && r.Role == "human"));
    }

    // Regression: neither the credential nor a stray token may reach the call record or any log line.
    [Fact]
    public async Task Neither_the_credential_nor_a_stray_token_is_serialized_or_logged()
    {
        var records = new List<string>();
        var log = Substitute.For<ICallLog>();
        log.When(l => l.Record(Arg.Any<CallRecord>())).Do(c => records.Add(JsonSerializer.Serialize(c.Arg<CallRecord>(), JsonlCallLog.Json)));
        var logged = new CapturingLoggerProvider();
        await using var server = await TestServer.StartConnectedAsync("human", operatorProfile: true, replace: s => s
            .AddSingleton(log)
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logged)));
        var credential = server.Services.GetRequiredService<IConfiguration>()["Identity:Credential"]!;
        var stray = TestTokens.Mint("default", "pm", "pm-1");

        await server.CallAsync("get_role_tools", new() { ["token"] = stray });
        await server.CallAsync("get_role_tools", new() { ["token"] = "garbage.token.value" });

        records.ShouldNotBeEmpty();
        logged.Lines.ShouldNotBeEmpty();
        foreach (var text in records.Concat(logged.Lines))
        {
            text.ShouldNotContain(credential);
            text.ShouldNotContain(stray);
            text.ShouldNotContain("garbage.token.value");
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => _lines;

        public ILogger CreateLogger(string categoryName) => new Capture(_lines);

        public void Dispose()
        {
        }

        private sealed class Capture(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{formatter(state, exception)} {exception}");
        }
    }

    [Fact]
    public async Task A_call_without_a_token_is_not_flagged()
    {
        var log = Substitute.For<ICallLog>();
        await using var server = await TestServer.StartConnectedAsync("human", operatorProfile: true, replace: s => s.AddSingleton(log));

        await server.CallAsync("get_role_tools");

        log.Received(1).Record(Arg.Is<CallRecord>(r => !r.StrayIdentity));
    }

    [Fact]
    public async Task Calls_are_refused_once_the_credential_expires()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var server = await TestServer.StartConnectedAsync("human", operatorProfile: true, clock: clock);
        (await server.CallAsync("get_role_tools")).IsError.ShouldNotBe(true);

        clock.Advance(TimeSpan.FromHours(2));
        var result = await server.CallAsync("get_role_tools");

        Violation(result, "code").ShouldBe("invalid-token");
        Violation(result, "message").ShouldStartWith("Credential expired; lease over");
    }

    // The validator and the per-call lease check agree: valid a tick before exp, refused at exp itself.
    [Fact]
    public async Task The_lease_ends_at_exactly_the_credentials_expiry()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
        await using var server = await TestServer.StartConnectedAsync("human", operatorProfile: true, clock: clock);

        clock.Advance(TimeSpan.FromHours(1) - TimeSpan.FromMilliseconds(1));
        (await server.CallAsync("get_role_tools")).IsError.ShouldNotBe(true);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Violation(await server.CallAsync("get_role_tools"), "message").ShouldStartWith("Credential expired; lease over");
    }

    [Fact]
    public async Task An_invalid_credential_stops_startup_without_echoing_it()
    {
        const string credential = "not.a-valid.credential";
        using var host = TestServer.Build([], TestServer.ConnectedConfig(credential));

        Exception? failure = null;
        try
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (Exception e)
        {
            failure = e;
        }

        failure.ShouldNotBeNull().Message.ShouldContain("Identity:Credential is not valid");
        failure.Message.ShouldNotContain(credential);
    }

    [Fact]
    public async Task A_validator_that_throws_stops_startup_without_echoing_its_message_or_the_credential()
    {
        const string credential = "not.a-valid.credential";
        const string secret = "KEYMATERIAL-9f3";
        var validator = Substitute.For<AgentWorkflow.Application.Security.ITokenValidator>();
        validator.Validate(Arg.Any<string>()).Returns(_ => throw new InvalidOperationException(secret + credential));
        using var host = TestServer.Build([], TestServer.ConnectedConfig(credential), s => s.AddSingleton(validator));

        var failure = await Should.ThrowAsync<Exception>(() => host.StartAsync(TestContext.Current.CancellationToken));

        failure.Message.ShouldContain("Identity:Credential is not valid");
        failure.Message.ShouldContain(nameof(InvalidOperationException));
        failure.Message.ShouldNotContain(secret);
        failure.Message.ShouldNotContain(credential);
        failure.Message.ShouldContain(". Mint a fresh credential");
        failure.Message.ShouldNotContain("..");
    }
}
