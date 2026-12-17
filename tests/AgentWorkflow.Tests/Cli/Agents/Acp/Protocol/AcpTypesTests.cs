using AgentWorkflow.Core.Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Cli.Agents.Acp.Protocol;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents.Acp.Protocol;

public class AcpTypesTests
{
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, AcpJson.Options);

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, AcpJson.Options)!;

    [Fact]
    public void A_prompt_serialises_to_the_wire_shape_with_optional_members_omitted()
    {
        var request = new PromptRequest { SessionId = "s1", Prompt = [new ContentBlockText { Text = "hi" }] };

        Serialize(request).ShouldBe("""{"sessionId":"s1","prompt":[{"type":"text","text":"hi"}]}""");
    }

    [Fact]
    public void A_message_chunk_update_reads_as_its_variant_with_the_content_block_inside()
    {
        var notification = Read<SessionNotification>(
            """{"sessionId":"s1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"hello"}}}""");

        notification.SessionId.ShouldBe("s1");
        var chunk = notification.Update.ShouldBeOfType<SessionUpdateAgentMessageChunk>();
        chunk.Content.ShouldBeOfType<ContentBlockText>().Text.ShouldBe("hello");
    }

    [Fact]
    public void An_unknown_update_kind_is_rejected_rather_than_read_as_another_variant()
    {
        Should.Throw<JsonException>(() =>
            Read<SessionNotification>("""{"sessionId":"s1","update":{"sessionUpdate":"from_the_future"}}"""));
    }

    [Fact]
    public void A_stop_reason_uses_the_snake_case_wire_value()
    {
        Read<PromptResponse>("""{"stopReason":"max_turn_requests"}""").StopReason.ShouldBe(StopReason.MaxTurnRequests);
        Serialize(new PromptResponse { StopReason = StopReason.EndTurn }).ShouldBe("""{"stopReason":"end_turn"}""");
    }

    [Fact]
    public void A_permission_outcome_carries_its_discriminator_and_fields()
    {
        Serialize(new RequestPermissionResponse { Outcome = new RequestPermissionOutcomeSelected { OptionId = "allow" } })
            .ShouldBe("""{"outcome":{"outcome":"selected","optionId":"allow"}}""");
        Serialize(new RequestPermissionResponse { Outcome = new RequestPermissionOutcomeCancelled() })
            .ShouldBe("""{"outcome":{"outcome":"cancelled"}}""");
    }

    [Fact]
    public void An_mcp_server_without_a_type_is_stdio_and_is_written_without_one()
    {
        var servers = Read<NewSessionRequest>(
            """{"cwd":"C:/w","mcpServers":[{"name":"a","command":"c","args":["x"],"env":[]},{"type":"http","name":"b","url":"http://h","headers":[]}]}""")
            .McpServers;

        servers.Count.ShouldBe(2);
        servers[0].ShouldBeOfType<McpServerStdio>().Command.ShouldBe("c");
        servers[1].ShouldBeOfType<McpServerHttp>().Url.ShouldBe("http://h");
        Serialize(new McpServerStdio { Name = "a", Command = "c", Args = [], Env = [] }).ShouldBe("""{"name":"a","command":"c","args":[],"env":[]}""");
        Serialize<McpServer>(new McpServerHttp { Name = "b", Url = "http://h", Headers = [] }).ShouldBe("""{"type":"http","name":"b","url":"http://h","headers":[]}""");
    }

    [Fact]
    public void The_generator_pins_the_sha256_of_the_committed_schema()
    {
        var scripts = Path.Combine(RepoRoot(), "scripts");
        var header = File.ReadAllText(Path.Combine(scripts, "generate-acp-types.mjs"));
        var pinned = Regex.Match(header, @"^//\s+sha256:\s+([0-9a-f]{64})", RegexOptions.Multiline).Groups[1].Value;
        var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(scripts, "generate-acp-types.schema.json"))));

        pinned.ShouldNotBeEmpty();
        actual.ShouldBe(pinned);
        header.ShouldContain("tag:    schema-v1.26.0");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "scripts", "generate-acp-types.mjs")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
