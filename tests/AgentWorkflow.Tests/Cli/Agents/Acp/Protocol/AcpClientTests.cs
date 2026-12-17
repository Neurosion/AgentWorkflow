using AgentWorkflow.Core.Contracts;
using System.Collections.Concurrent;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Cli.Agents.Acp.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents.Acp.Protocol;

// A PowerShell 7 script is the stub ACP agent (same host assumption as StreamingProcessRunnerTests). Which turn it
// plays is chosen by the prompt text.
public class AcpClientTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly IReadOnlyList<EnvVar> PassThrough = [new("PATH", null, null), new("SystemRoot", null, null), new("HOME", null, null)];

    private const string StubAgent = """
        function Send($o) { [Console]::Out.WriteLine(($o | ConvertTo-Json -Compress -Depth 10)) }
        function Reply($id, $result) { Send @{ jsonrpc = '2.0'; id = $id; result = $result } }
        function Chunk($text) {
          Send @{ jsonrpc = '2.0'; method = 'session/update'; params = @{ sessionId = 'sess-1'; update = @{ sessionUpdate = 'agent_message_chunk'; content = @{ type = 'text'; text = $text } } } }
        }
        while ($true) {
          $line = [Console]::In.ReadLine()
          if ($null -eq $line) { break }
          $m = $line | ConvertFrom-Json
          if ($m.method -eq 'initialize') {
            Reply $m.id @{ protocolVersion = 1; agentCapabilities = @{ loadSession = $false } }
          } elseif ($m.method -eq 'session/new') {
            Reply $m.id @{ sessionId = 'sess-1' }
          } elseif ($m.method -eq 'session/prompt') {
            $text = $m.params.prompt[0].text
            if ($text -eq 'hello') {
              Chunk 'one'
              Chunk 'two'
              Send @{ jsonrpc = '2.0'; id = 100; method = 'session/request_permission'; params = @{ sessionId = 'sess-1'; toolCall = @{ toolCallId = 't1' }; options = @(@{ optionId = 'allow'; name = 'Allow'; kind = 'allow_once' }) } }
              $answer = [Console]::In.ReadLine() | ConvertFrom-Json
              Chunk ('permission:' + $answer.result.outcome.outcome + ':' + $answer.result.outcome.optionId)
              Reply $m.id @{ stopReason = 'end_turn' }
            } elseif ($text -eq 'wait') {
              Chunk 'waiting'
              while ($true) {
                $next = [Console]::In.ReadLine()
                if ($null -eq $next) { exit 9 }
                $n = $next | ConvertFrom-Json
                if ($n.method -eq 'session/cancel') { break }
              }
              Reply $m.id @{ stopReason = 'cancelled' }
            } elseif ($text -eq 'fail') {
              Send @{ jsonrpc = '2.0'; id = $m.id; error = @{ code = -32602; message = 'bad prompt'; data = @{ why = 'test' } } }
            } elseif ($text -eq 'fs') {
              Send @{ jsonrpc = '2.0'; id = 200; method = 'fs/read_text_file'; params = @{ sessionId = 'sess-1'; path = 'x' } }
              $answer = [Console]::In.ReadLine() | ConvertFrom-Json
              Chunk ('fs:' + $answer.error.code)
              Reply $m.id @{ stopReason = 'end_turn' }
            } elseif ($text -eq 'future') {
              Send @{ jsonrpc = '2.0'; method = 'session/update'; params = @{ sessionId = 'sess-1'; update = @{ sessionUpdate = 'from_the_future' } } }
              Chunk 'after'
              Reply $m.id @{ stopReason = 'end_turn' }
            } elseif ($text -eq 'flood') {
              Chunk 'first'
              1..5000 | ForEach-Object { [Console]::Out.WriteLine('noise ' + $_) }
              Reply $m.id @{ stopReason = 'end_turn' }
            } elseif ($text -eq 'die') {
              exit 3
            }
          }
        }
        """;

    private sealed class Recorder : IAcpClientHandler
    {
        public Exception? FailUpdates { get; init; }

        public Exception? FailPermissions { get; init; }

        public ConcurrentQueue<SessionUpdate> Updates { get; } = new();

        public ConcurrentQueue<RequestPermissionRequest> Permissions { get; } = new();

        public ValueTask OnSessionUpdateAsync(SessionNotification notification, CancellationToken ct)
        {
            Updates.Enqueue(notification.Update);
            if (FailUpdates is not null)
            {
                throw FailUpdates;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<RequestPermissionResponse> OnRequestPermissionAsync(RequestPermissionRequest request, CancellationToken ct)
        {
            Permissions.Enqueue(request);
            if (FailPermissions is not null)
            {
                throw FailPermissions;
            }

            return ValueTask.FromResult(new RequestPermissionResponse { Outcome = new RequestPermissionOutcomeSelected { OptionId = request.Options[0].OptionId } });
        }

        public IReadOnlyList<string> ChunkTexts() =>
            [.. Updates.OfType<SessionUpdateAgentMessageChunk>().Select(c => c.Content.ShouldBeOfType<ContentBlockText>().Text)];
    }

    private static AcpClient Start(Recorder recorder, string? executable = null) =>
        AcpClient.Start(
            new StreamingProcessRunner(),
            new CommandInvocation(executable ?? "pwsh", ["-NoProfile", "-NonInteractive", "-Command", StubAgent], null, TimeSpan.FromSeconds(60), 100_000, PassThrough),
            recorder,
            Ct);

    private static async Task<(AcpClient Client, string SessionId)> Session(Recorder recorder)
    {
        var client = Start(recorder);
        var init = await client.InitializeAsync(new InitializeRequest { ProtocolVersion = 1 }, Ct);
        init.ProtocolVersion.ShouldBe((ushort)1);
        var session = await client.NewSessionAsync(new NewSessionRequest { Cwd = Environment.CurrentDirectory, McpServers = [] }, Ct);
        return (client, session.SessionId);
    }

    private static PromptRequest Prompt(string sessionId, string text) =>
        new() { SessionId = sessionId, Prompt = [new ContentBlockText { Text = text }] };

    // Handshake, session and prompt against a stub agent over stdio.
    [Fact]
    public async Task Handshake_session_and_prompt_deliver_updates_in_order_and_the_stop_reason()
    {
        var recorder = new Recorder();
        var (client, sessionId) = await Session(recorder);
        await using var _ = client;

        sessionId.ShouldBe("sess-1");
        var response = await client.PromptAsync(Prompt(sessionId, "hello"), Ct);

        response.StopReason.ShouldBe(StopReason.EndTurn);
        recorder.ChunkTexts().ShouldBe(["one", "two", "permission:selected:allow"]);
    }

    [Fact]
    public async Task A_permission_request_from_the_agent_reaches_the_handler_and_its_answer_goes_back()
    {
        var recorder = new Recorder();
        var (client, sessionId) = await Session(recorder);
        await using var _ = client;

        await client.PromptAsync(Prompt(sessionId, "hello"), Ct);

        var asked = recorder.Permissions.ShouldHaveSingleItem();
        asked.ToolCall.ToolCallId.ShouldBe("t1");
        asked.Options.Select(o => (o.OptionId, o.Kind)).ShouldBe([("allow", PermissionOptionKind.AllowOnce)]);
    }

    [Fact]
    public async Task Cancel_ends_a_waiting_turn_with_the_cancelled_stop_reason()
    {
        var recorder = new Recorder();
        var (client, sessionId) = await Session(recorder);
        await using var _ = client;

        var turn = client.PromptAsync(Prompt(sessionId, "wait"), Ct);
        while (recorder.Updates.IsEmpty)
        {
            await Task.Delay(20, Ct);
        }

        turn.IsCompleted.ShouldBeFalse();
        await client.CancelAsync(sessionId, Ct);

        (await turn.WaitAsync(TimeSpan.FromSeconds(30), Ct)).StopReason.ShouldBe(StopReason.Cancelled);
    }

    [Fact]
    public async Task A_json_rpc_error_surfaces_as_an_acp_exception_with_code_and_data()
    {
        var (client, sessionId) = await Session(new Recorder());
        await using var _ = client;

        var error = await Should.ThrowAsync<AcpException>(() => client.PromptAsync(Prompt(sessionId, "fail"), Ct));

        error.Code.ShouldBe(-32602);
        error.Message.ShouldBe("bad prompt");
        error.ErrorData!.Value.GetProperty("why").GetString().ShouldBe("test");
    }

    [Fact]
    public async Task A_filesystem_request_from_the_agent_is_answered_method_not_found()
    {
        var recorder = new Recorder();
        var (client, sessionId) = await Session(recorder);
        await using var _ = client;

        await client.PromptAsync(Prompt(sessionId, "fs"), Ct);

        recorder.ChunkTexts().ShouldBe(["fs:-32601"]);
    }

    [Fact]
    public async Task An_update_kind_the_client_does_not_know_is_skipped_and_the_turn_completes()
    {
        var recorder = new Recorder();
        var (client, sessionId) = await Session(recorder);
        await using var _ = client;

        var response = await client.PromptAsync(Prompt(sessionId, "future"), Ct);

        response.StopReason.ShouldBe(StopReason.EndTurn);
        recorder.ChunkTexts().ShouldBe(["after"]);
    }

    [Fact]
    public async Task An_agent_that_exits_mid_turn_fails_the_pending_prompt_and_later_calls()
    {
        var (client, sessionId) = await Session(new Recorder());
        await using var _ = client;

        var first = await Should.ThrowAsync<AcpConnectionClosedException>(() => client.PromptAsync(Prompt(sessionId, "die"), Ct));
        var later = await Should.ThrowAsync<AcpConnectionClosedException>(() => client.PromptAsync(Prompt(sessionId, "hello"), Ct));

        first.Message.ShouldContain("exit code 3");
        later.Message.ShouldBe(first.Message);
    }

    [Fact]
    public async Task An_agent_that_does_not_start_fails_the_first_request_with_the_start_error()
    {
        await using var client = Start(new Recorder(), "definitely-not-an-executable-7f3a");

        var error = await Should.ThrowAsync<AcpConnectionClosedException>(() => client.InitializeAsync(new InitializeRequest { ProtocolVersion = 1 }, Ct));

        error.Message.ShouldStartWith("ACP agent did not start");
    }

    [Fact]
    public async Task A_session_handler_that_throws_fails_the_pending_prompt_and_the_agent_output_keeps_draining()
    {
        var (client, sessionId) = await Session(new Recorder { FailUpdates = new InvalidOperationException("handler boom") });

        var error = await Should.ThrowAsync<AcpConnectionClosedException>(() => client.PromptAsync(Prompt(sessionId, "flood"), Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        error.Message.ShouldContain("handler boom");
        await Should.NotThrowAsync(async () => await client.DisposeAsync());
    }

    [Fact]
    public async Task A_permission_handler_that_throws_fails_the_pending_prompt_and_dispose_stays_quiet()
    {
        var (client, sessionId) = await Session(new Recorder { FailPermissions = new InvalidOperationException("permission boom") });

        var error = await Should.ThrowAsync<AcpConnectionClosedException>(() => client.PromptAsync(Prompt(sessionId, "hello"), Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        error.Message.ShouldContain("permission boom");
        await Should.NotThrowAsync(async () => await client.DisposeAsync());
    }

    [Fact]
    public async Task A_request_after_a_handler_failure_is_refused_with_the_same_reason()
    {
        var (client, sessionId) = await Session(new Recorder { FailUpdates = new InvalidOperationException("handler boom") });
        await using var _ = client;
        await Should.ThrowAsync<AcpConnectionClosedException>(() => client.PromptAsync(Prompt(sessionId, "future"), Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));

        var later = await Should.ThrowAsync<AcpConnectionClosedException>(() => client.PromptAsync(Prompt(sessionId, "hello"), Ct));

        later.Message.ShouldContain("handler boom");
    }
}
