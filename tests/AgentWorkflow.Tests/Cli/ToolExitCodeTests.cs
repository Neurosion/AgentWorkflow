using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Cli.Tool;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// Tool verb exit codes: 0 ok, 1 refusal, 2 usage or configuration, 3 store failure; stdout empty on every non-zero exit.
public sealed class ToolExitCodeTests
{
    private static readonly JsonElement GetSchema = Schema("""{"properties":{"item":{"type":"string"},"token":{"type":"string"}},"required":["item","token"]}""");

    private static readonly JsonElement SubmitSchema = Schema("""{"properties":{"item":{"type":"string"},"output":{},"token":{"type":"string"}},"required":["item","output","token"]}""");

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static ToolReply Refused(params string[] codes) =>
        new(true, JsonSerializer.Serialize(new { violations = codes.Select(c => new { code = c, message = "m" }) }));

    // What the server answers for an absent, malformed, expired or foreign credential.
    private static ToolReply TokenRefused() =>
        new(true, JsonSerializer.Serialize(new { violations = new[] { new { code = "invalid-token", message = "Token not recognised.", target = "token" } } }));

    private sealed class Client(ToolSpec spec, Func<ToolReply> reply) : IToolRunner
    {
        public JsonObject? Arguments { get; private set; }

        public Task<IReadOnlyList<ToolSpec>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ToolSpec>>([spec]);

        public Task<ToolReply> CallAsync(string name, JsonObject arguments, CancellationToken ct)
        {
            Arguments = arguments;
            return Task.FromResult(reply());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<(int Code, string Out, string Err, Client Client)> Run(
        Func<ToolReply> reply, TextReader? stdin = null, JsonElement? schema = null, string tool = "get_item", params string[] args)
    {
        var client = new Client(new ToolSpec(tool, "T.", schema ?? GetSchema), reply);
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var code = await ToolCommand.RunAsync(args, (_, _) => Task.FromResult<IToolRunner>(client), _ => null, (_, _) => "tok", stdin ?? TextReader.Null, stdout, stderr, CancellationToken.None);
        return (code, stdout.ToString(), stderr.ToString(), client);
    }

    // TC-X1
    [Fact]
    public void An_ok_reply_exits_0() => ExitCodes.For(new ToolReply(false, "{}")).ShouldBe(0);

    // TC-X2
    [Fact]
    public async Task A_refusal_exits_1_with_nothing_on_stdout_and_the_violation_on_stderr()
    {
        var (code, stdout, stderr, _) = await Run(() => Refused("lease-held"), args: ["get", "AW-1"]);

        code.ShouldBe(1);
        stdout.ShouldBeEmpty();
        stderr.ShouldContain("lease-held");
    }

    // TC-X3
    [Fact]
    public async Task An_unknown_tool_exits_2_with_nothing_on_stdout()
    {
        var (code, stdout, stderr, _) = await Run(() => new ToolReply(false, "{}"), args: ["call", "nosuchtool"]);

        code.ShouldBe(2);
        stdout.ShouldBeEmpty();
        stderr.ShouldContain("unknown tool");
    }

    // TC-X3
    [Fact]
    public async Task A_call_without_a_tool_name_exits_2_with_the_usage_on_stderr()
    {
        var (code, stdout, stderr, _) = await Run(() => new ToolReply(false, "{}"), args: ["call"]);

        code.ShouldBe(2);
        stdout.ShouldBeEmpty();
        stderr.ShouldBe(ToolCommand.Usage + Environment.NewLine);
    }

    // TC-X4
    [Theory]
    [InlineData("@missing-output-file.json")]
    [InlineData("{not json")]
    [InlineData("@")]
    [InlineData("@.")]
    public async Task An_output_that_cannot_be_read_or_parsed_exits_2(string output)
    {
        var (code, stdout, stderr, _) = await Run(() => new ToolReply(false, "{}"), schema: SubmitSchema, tool: "submit", args: ["call", "submit", "AW-1", "--output", output]);

        code.ShouldBe(2);
        stdout.ShouldBeEmpty();
        stderr.ShouldNotBeEmpty();
    }

    // TC-X5
    [Fact]
    public async Task A_credential_the_server_refuses_exits_2()
    {
        var (code, stdout, stderr, _) = await Run(TokenRefused, args: ["get", "AW-1"]);

        code.ShouldBe(2);
        stdout.ShouldBeEmpty();
        stderr.ShouldContain("invalid-token");
    }

    // TC-X5: a host that cannot start (missing env file, no usable key) is a configuration failure.
    [Fact]
    public async Task A_host_that_cannot_start_exits_2()
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());

        var code = await ToolCommand.RunAsync(["get", "AW-1", "--env-file", "missing.env"], (_, _) => throw new FileNotFoundException("env file missing.env not found"), _ => null, (_, _) => "t", TextReader.Null, stdout, stderr, CancellationToken.None);

        code.ShouldBe(2);
        stdout.ToString().ShouldBeEmpty();
        stderr.ToString().ShouldContain("missing.env");
    }

    // TC-X6: a refusal that targets the token argument is usage, whatever identity code it carries; other targets stay refusals.
    [Fact]
    public void A_refusal_targeting_the_token_is_usage_and_any_other_target_is_a_refusal()
    {
        ExitCodes.UsageTarget.ShouldBe("token");
        ExitCodes.For(TokenRefused()).ShouldBe(2);
        var other = new ToolReply(true, JsonSerializer.Serialize(new { violations = new[] { new { code = "invalid-token", message = "m", target = "AW-1" } } }));
        ExitCodes.For(other).ShouldBe(1);
    }

    // TC-X7, TC-X8
    [Theory]
    [InlineData("store-unavailable")]
    [InlineData("store-busy")]
    public async Task A_store_failure_reply_exits_3_with_nothing_on_stdout(string storeCode)
    {
        var (code, stdout, stderr, _) = await Run(() => Refused(storeCode), args: ["get", "AW-1"]);

        code.ShouldBe(3);
        stdout.ShouldBeEmpty();
        stderr.ShouldContain(storeCode);
    }

    // TC-X9
    [Fact]
    public async Task A_store_exception_from_a_call_exits_3()
    {
        var (code, stdout, stderr, _) = await Run(() => throw new IOException("disk gone"), args: ["get", "AW-1"]);

        code.ShouldBe(3);
        stdout.ShouldBeEmpty();
        stderr.ShouldContain("disk gone");
    }

    // TC-X10
    [Fact]
    public void An_internal_error_stays_a_refusal() => ExitCodes.For(Refused(ToolReply.InternalError)).ShouldBe(1);

    // TC-X11: a store failure outranks the other codes in the same reply.
    [Fact]
    public void A_reply_with_a_refusal_and_a_store_code_exits_3()
    {
        ExitCodes.For(Refused("lease-held", "store-busy")).ShouldBe(3);
        ExitCodes.For(Refused("lease-held", "store-unavailable")).ShouldBe(3);
    }

    // TC-X12
    [Fact]
    public async Task Stdin_is_read_as_utf8_with_a_leading_bom_skipped()
    {
        var text = "{\"note\":\"grüße ☃\\nline\"}";
        var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray();

        var (code, _, _, client) = await Run(() => new ToolReply(false, "{}"), Utf8Stdin.Open(new MemoryStream(bytes)), SubmitSchema, "submit", "call", "submit", "AW-1", "--output", "@-");

        code.ShouldBe(0);
        client.Arguments!["output"]!["note"]!.GetValue<string>().ShouldBe("grüße ☃\nline");
    }

    // TC-X12
    [Theory]
    [InlineData(new byte[] { 0x7B, 0x22, 0x6E, 0x22, 0x3A, 0x22, 0x61, 0xFF, 0x62, 0x22, 0x7D }, true)]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x7B, 0x00, 0x7D, 0x00 }, true)]
    [InlineData(new byte[] { 0x6E, 0x6F, 0x74, 0x20, 0x6A, 0x73, 0x6F, 0x6E }, false)]
    public async Task Stdin_that_is_not_utf8_or_not_json_exits_2(byte[] bytes, bool namesUtf8)
    {
        var (code, stdout, stderr, _) = await Run(() => new ToolReply(false, "{}"), Utf8Stdin.Open(new MemoryStream(bytes)), SubmitSchema, "submit", "call", "submit", "AW-1", "--output", "@-");

        code.ShouldBe(2);
        stdout.ShouldBeEmpty();
        stderr.ShouldNotBeEmpty();
        if (namesUtf8)
        {
            stderr.ShouldContain("UTF-8");
        }
    }

    [Fact]
    public async Task Mint_without_a_role_exits_2()
    {
        var (code, _, stderr, _) = await Run(() => new ToolReply(false, "{}"), args: ["mint"]);

        code.ShouldBe(2);
        stderr.ShouldNotBeEmpty();
    }

    // TC-X13
    [Fact]
    public async Task A_success_prints_exactly_one_json_document()
    {
        var (code, stdout, stderr, _) = await Run(() => new ToolReply(false, "{\"id\":\"AW-1\"}"), args: ["get", "AW-1"]);

        code.ShouldBe(0);
        stderr.ShouldBeEmpty();
        using var doc = JsonDocument.Parse(stdout);
        doc.RootElement.GetProperty("id").GetString().ShouldBe("AW-1");
    }
}
