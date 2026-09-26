using System.Diagnostics;
using System.Text.Json;
using AgentWorkflow.Mcp.Cli;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Cli;

// The verb end to end: stdin JSON → realpath → claimed item from the fake vault → exit code + stderr.
public sealed class PreToolUseHookTests : IDisposable
{
    private const string Live = "2099-01-01T00:00:00Z";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly TempRepo _repo = new();
    private readonly FakeVault _vault = new();

    public void Dispose() => _repo.Dispose();

    private static string Leased(string type, string owner = "dev-1", string expires = Live, string scope = "  - src/A/**") =>
        Notes.Typed(type, "backlog", $"parent: \"[[AW-US-1]]\"\nlease:\n  owner: {owner}\n  expires: {expires}\nscope:\n{scope}");

    private string Input(string filePath, string? cwd = null) =>
        JsonSerializer.Serialize(new { session_id = "s", cwd = cwd ?? _repo.Root, hook_event_name = "PreToolUse", tool_name = "Edit", tool_input = new { file_path = filePath } });

    private IHost Host(HttpMessageHandler? handler = null, string actor = "dev-1", Dictionary<string, string?>? extra = null)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        var config = TestServer.Config();
        foreach (var (k, v) in extra ?? [])
        {
            config[k] = v;
        }

        builder.Configuration.AddInMemoryCollection(config).AddCommandLine(HookCommand.Options(["hook", "pre-tool-use", "--role", "dev", "--actor", actor]));
        builder.AddAgentWorkflowServer();
        builder.Services.AddSingleton(new HttpClient(handler ?? _vault.Handler));
        return builder.Build();
    }

    private async Task<(int Code, string Stderr)> Run(string stdin, Func<IHost>? host = null)
    {
        using var err = new StringWriter();
        var code = await HookCommand.RunAsync(host ?? (() => Host()), new StringReader(stdin), err, Ct);
        return (code, err.ToString());
    }

    // TP-126
    [Fact]
    public async Task In_scope_edit_exits_0()
    {
        _vault.Add("AW-US-1-T1", Leased("task"));

        var (code, stderr) = await Run(Input("src/A/x.cs"));

        code.ShouldBe(0, stderr);
    }

    [Fact]
    public async Task Out_of_scope_exits_2_naming_path_and_scope()
    {
        _vault.Add("AW-US-1-T1", Leased("task"));

        var (code, stderr) = await Run(Input("docs/x.md"));

        code.ShouldBe(2);
        stderr.ShouldContain("out-of-scope");
        stderr.ShouldContain("docs/x.md");
        stderr.ShouldContain("src/A/**");
    }

    [Fact]
    public async Task No_claim_exits_2_no_file_scope()
    {
        var (code, stderr) = await Run(Input("src/A/x.cs"));

        code.ShouldBe(2);
        stderr.ShouldContain("no-file-scope");
    }

    [Fact]
    public async Task Store_fault_exits_2()
    {
        _vault.Intercept = _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);

        var (code, stderr) = await Run(Input("src/A/x.cs"));

        code.ShouldBe(2);
        stderr.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Startup_failure_or_any_exception_exits_2()
    {
        (await Run(Input("src/A/x.cs"), () => Host(actor: ""))).Code.ShouldBe(2);
        (await Run(Input("src/A/x.cs"), () => throw new InvalidOperationException("boom"))).Code.ShouldBe(2);
    }

    // TP-127
    [Fact]
    public async Task Leases_on_unscoped_types_are_ignored()
    {
        _vault.Add("AW-US-1", Leased("story", scope: "  - src/**"));

        (await Run(Input("src/A/x.cs"))).Code.ShouldBe(2);
    }

    [Fact]
    public async Task Other_holders_and_expired_leases_are_not_the_claim()
    {
        _vault.Add("AW-US-1-T1", Leased("task", owner: "dev-2"));
        _vault.Add("AW-US-1-T2", Leased("task", expires: "2020-01-01T00:00:00Z"));

        (await Run(Input("src/A/x.cs"))).Code.ShouldBe(2);
    }

    [Fact]
    public async Task Several_claims_exit_2_not_first_match()
    {
        _vault.Add("AW-US-1-T1", Leased("task"));
        _vault.Add("AW-US-1-T2", Leased("task", scope: "  - docs/**"));

        var (code, stderr) = await Run(Input("src/A/x.cs"));

        code.ShouldBe(2);
        stderr.ShouldContain("AW-US-1-T1");
        stderr.ShouldContain("AW-US-1-T2");
    }

    // TP-129
    [Theory]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"cwd\":\"/tmp\"}")]
    [InlineData("{\"cwd\":\"/tmp\",\"tool_input\":{}}")]
    [InlineData("{\"tool_input\":{\"file_path\":\"src/A/x.cs\"}}")]
    public async Task Bad_stdin_exits_2(string stdin)
    {
        _vault.Add("AW-US-1-T1", Leased("task"));

        (await Run(stdin)).Code.ShouldBe(2);
    }

    // TP-130
    [Fact]
    public async Task Slow_store_exits_2_within_timeout()
    {
        var timeout = TimeSpan.FromMilliseconds(300);
        var watch = Stopwatch.StartNew();

        var (code, stderr) = await Run(Input("src/A/x.cs"), () => Host(new Hang(), extra: new() { ["Hook:Timeout"] = timeout.ToString() }));

        code.ShouldBe(2);
        stderr.ShouldContain("no answer within");
        watch.Elapsed.ShouldBeLessThan(timeout + TimeSpan.FromSeconds(3));
    }

    // TP-131..134 through the verb: escapes block before the store is asked.
    [Fact]
    public async Task Symlink_escape_exits_2()
    {
        _vault.Add("AW-US-1-T1", Leased("task", scope: "  - '**'"));
        _repo.Link(_repo.In("src", "A", "leak.cs"), Path.Combine(_repo.Outside, "secret.cs"), directory: false);

        var (code, stderr) = await Run(Input("src/A/leak.cs"));

        code.ShouldBe(2);
        stderr.ShouldContain("path-outside-root");
    }

    [Fact]
    public async Task No_git_ancestor_exits_2()
    {
        _vault.Add("AW-US-1-T1", Leased("task", scope: "  - '**'"));

        (await Run(Input("secret.cs", cwd: _repo.Outside))).Code.ShouldBe(2);
    }

    // Ignores cancellation, as a wedged transport might.
    private sealed class Hang : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), CancellationToken.None);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }
}
