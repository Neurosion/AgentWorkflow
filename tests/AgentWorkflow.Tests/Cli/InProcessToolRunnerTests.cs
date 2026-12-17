using System.Text.Json.Nodes;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Tests.Security;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// The aw verbs run the tools in the aw process through the same ToolCalls as the MCP server, so one call gets one answer from both.
public sealed class InProcessToolRunnerTests
{
    // The server and the runner read the same configuration; the runner takes it from an env file, as `aw` does.
    private static string EnvFile(IDictionary<string, string?> config)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("aw-runner").FullName, "test.env");
        File.WriteAllLines(path, config.Where(c => c.Value is not null).Select(c => $"{c.Key.Replace(":", "__")}={c.Value}"));
        return path;
    }

    private static JsonObject Args(string token, params (string Key, object Value)[] arguments)
    {
        var args = new JsonObject { ["token"] = token };
        foreach (var (key, value) in arguments)
        {
            args[key] = JsonValue.Create(value);
        }

        return args;
    }

    public static TheoryData<string, string, string, bool> Calls => new()
    {
        { "get_item", "dev", "present", false },
        { "get_item", "dev", "missing", false },
        { "get_item", "dev", "none", false },
        { "claim_next", "dev", "missing", false },
        { "claim_next", "human", "none", false },
        { "check_file_scope", "dev", "present", false },
        { "get_context", "dev", "present", false },
        { "get_role_tools", "human", "none", true },
        { "workflow_summary", "human", "none", true },
        { "workflow_summary", "dev", "none", true },
    };

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_verb_and_the_matching_mcp_tool_give_the_same_result(string tool, string role, string shape, bool operatorProfile)
    {
        var config = operatorProfile ? TestServer.OperatorConfig() : TestServer.Config();
        var token = TestTokens.Mint("default", role, "actor-1");
        await using var server = await TestServer.StartAsync(config, null, token);
        await server.SeedAsync("STORY-001", "open", "story");
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(config)], TestContext.Current.CancellationToken);

        var arguments = shape switch
        {
            "present" => Args(token, ("item", "STORY-001"), ("stage", "open"), ("path", "src/x.cs")),
            "missing" => Args(token, ("item", "NOPE-1")),
            _ => Args(token),
        };
        var viaCli = await runner.CallAsync(tool, arguments, TestContext.Current.CancellationToken);
        var viaMcp = await server.CallAsync(tool, arguments.ToDictionary(a => a.Key, a => (object?)a.Value!.GetValue<string>()));

        viaCli.IsError.ShouldBe(viaMcp.IsError == true);
        viaCli.Text.ShouldBe(viaMcp.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Single().Text);
    }

    [Fact]
    public async Task A_bad_token_is_refused_with_invalid_token_like_the_server_does()
    {
        var config = TestServer.Config();
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(config)], TestContext.Current.CancellationToken);

        var reply = await runner.CallAsync("get_item", Args("not-a-token", ("item", "STORY-001")), TestContext.Current.CancellationToken);

        reply.IsError.ShouldBeTrue();
        reply.Text.ShouldContain("invalid-token");
    }

    [Fact]
    public async Task A_missing_argument_is_refused_by_the_shared_argument_check()
    {
        var config = TestServer.Config();
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(config)], TestContext.Current.CancellationToken);

        var reply = await runner.CallAsync("get_item", Args(TestTokens.Mint("default", "dev", "actor-1")), TestContext.Current.CancellationToken);

        reply.IsError.ShouldBeTrue();
        reply.Text.ShouldContain("invalid-argument");
    }

    [Fact]
    public async Task A_role_is_refused_a_tool_it_may_not_call()
    {
        var config = TestServer.Config();
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(config)], TestContext.Current.CancellationToken);

        var reply = await runner.CallAsync("claim_next", Args(TestTokens.Mint("default", "human", "actor-1")), TestContext.Current.CancellationToken);

        reply.IsError.ShouldBeTrue();
        reply.Text.ShouldContain("role-denied");
    }

    [Fact]
    public async Task The_operator_profile_lists_the_operator_tools_and_the_agent_profile_does_not()
    {
        var agent = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(TestServer.Config())], TestContext.Current.CancellationToken);
        var operatorRunner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(TestServer.OperatorConfig())], TestContext.Current.CancellationToken);
        await using (agent)
        await using (operatorRunner)
        {
            (await agent.ListAsync(TestContext.Current.CancellationToken)).Select(t => t.Name).ShouldContain("claim_next");
            (await agent.ListAsync(TestContext.Current.CancellationToken)).Select(t => t.Name).ShouldNotContain("workflow_summary");
            (await operatorRunner.ListAsync(TestContext.Current.CancellationToken)).Select(t => t.Name).ShouldContain("workflow_summary");
        }
    }

    [Fact]
    public async Task The_listed_tools_are_the_ones_the_mcp_server_lists()
    {
        var config = TestServer.Config();
        await using var server = await TestServer.StartAsync(config, null, TestTokens.Mint("default", "dev", "actor-1"));
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(config)], TestContext.Current.CancellationToken);

        var listed = await server.Client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var local = await runner.ListAsync(TestContext.Current.CancellationToken);

        local.Select(t => t.Name).Order().ShouldBe(listed.Select(t => t.Name).Order());
        foreach (var tool in local)
        {
            tool.Description.ShouldBe(listed.Single(t => t.Name == tool.Name).Description);
            tool.InputSchema.GetRawText().ShouldBe(listed.Single(t => t.Name == tool.Name).JsonSchema.GetRawText());
        }
    }

    [Fact]
    public async Task A_credential_for_one_item_is_refused_on_another_through_the_runner()
    {
        var credential = SignedTokenMinter.Ecdsa(
            Options.Create(new TokenOptions { PrivateKeyPath = TestKeys.Primary.PrivateKeyPath, Lifetime = TimeSpan.FromHours(1) }),
            TimeProvider.System).Mint(new TokenClaims("default", "dev", "actor-1", "STORY-001"));
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(TestServer.Config())], TestContext.Current.CancellationToken);

        var reply = await runner.CallAsync("get_item", Args(credential, ("item", "STORY-002")), TestContext.Current.CancellationToken);

        reply.IsError.ShouldBeTrue();
        reply.Text.ShouldContain("item-out-of-scope");
    }

    [Fact]
    public async Task An_invalid_server_profile_stops_the_runner_at_startup()
    {
        var config = TestServer.Config();
        config["Server:Profile"] = "nonsense";

        await Should.ThrowAsync<Exception>(async () =>
            await InProcessToolRunner.StartAsync(["--env-file", EnvFile(config)], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_cli_reports_a_missing_argument_with_the_same_invalid_argument_violation_as_mcp()
    {
        var config = TestServer.Config();
        var token = TestTokens.Mint("default", "dev", "actor-1");
        await using var server = await TestServer.StartAsync(config, null, token);
        var viaMcp = await server.CallAsync("get_item", new() { ["token"] = token });
        var (code, _, stderr) = await RunVerb(Signing(config), "get", "--Identity:Role", "dev", "--Identity:Actor", "actor-1");

        code.ShouldBe(1);
        // Connection mode lists no token argument; the argument-mode server lists it.
        stderr.Trim().ShouldBe(viaMcp.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Single().Text.Replace(", token (string, required)", ""));
        stderr.ShouldContain("invalid-argument");
    }

    [Fact]
    public async Task A_setting_that_differs_from_the_credential_is_refused_before_any_call()
    {
        var config = TestServer.ConnectedConfig(TestTokens.Mint("default", "dev", "actor-1"));

        var (code, _, stderr) = await RunVerb(config, "get", "STORY-001", "--Identity:Role", "human");

        code.ShouldBe(2);
        stderr.ShouldContain("Identity:Role is 'human' but the credential already fixes role 'dev'; it cannot be overridden");
    }

    [Fact]
    public async Task A_setting_equal_to_the_credential_runs_as_the_credential()
    {
        var config = TestServer.ConnectedConfig(TestTokens.Mint("default", "dev", "actor-1"));

        var (code, stdout, stderr) = await RunVerb(config, "get", "NOPE-1", "--Identity:Role", "dev", "--Identity:Actor=actor-1");

        (stdout + stderr).ShouldContain("not-found");
        code.ShouldBe(1);
    }

    [Fact]
    public async Task Identity_settings_without_a_credential_are_signed_in_process_and_the_call_runs_as_that_role()
    {
        var (code, stdout, stderr) = await RunVerb(Signing(TestServer.Config()), "get", "NOPE-1", "--Identity:Role", "dev", "--Identity:Actor", "actor-1");

        (stdout + stderr).ShouldContain("not-found");
        code.ShouldBe(1);
    }

    [Fact]
    public async Task Settings_in_the_env_file_sign_too()
    {
        var config = Signing(TestServer.Config());
        config["Identity:Role"] = "dev";
        config["Identity:Actor"] = "actor-1";

        var (code, stdout, stderr) = await RunVerb(config, "get", "NOPE-1");

        (stdout + stderr).ShouldContain("not-found");
        code.ShouldBe(1);
    }

    [Fact]
    public async Task Without_a_credential_or_a_signing_key_the_settings_are_an_error()
    {
        var config = TestServer.Config();
        var lonely = Path.Combine(Directory.CreateTempSubdirectory("aw-nokey").FullName, "lonely.public.pem");
        File.Copy(TestKeys.Primary.PublicKeyPath, lonely);
        config["Session:PublicKeyPath"] = lonely;

        var (code, _, stderr) = await RunVerb(config, "get", "NOPE-1", "--Identity:Role", "dev");

        code.ShouldBe(2);
        stderr.ShouldContain("no Identity:Credential and no signing key");
    }

    [Fact]
    public async Task A_setting_that_fills_a_claim_the_credential_leaves_open_is_kept()
    {
        var credential = SignedTokenMinter.Ecdsa(
            Options.Create(new TokenOptions { PrivateKeyPath = TestKeys.Primary.PrivateKeyPath, Lifetime = TimeSpan.FromHours(1) }),
            TimeProvider.System).Mint(new TokenClaims("default", "dev", null));
        var config = TestServer.ConnectedConfig(credential);
        config["Identity:Actor"] = "filled-actor";
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(config)], TestContext.Current.CancellationToken);

        (runner.Identity.Role, runner.Identity.Actor, runner.Identity.Workflow).ShouldBe(("dev", "filled-actor", "default"));
        runner.Identity.Expires.ShouldNotBeNull();
    }

    [Fact]
    public async Task The_signed_credential_is_decoded_into_the_options_once()
    {
        await using var runner = await InProcessToolRunner.StartAsync(["--env-file", EnvFile(Signing(TestServer.Config())), "--Identity:Role", "human", "--Identity:Actor=jo"], TestContext.Current.CancellationToken);

        (runner.Identity.Role, runner.Identity.Actor, runner.Identity.Workflow).ShouldBe(("human", "jo", "default"));
        runner.Identity.Credential.ShouldNotBeNullOrEmpty();
        runner.Identity.Expires.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_credential_in_an_env_file_from_mint_format_env_works_end_to_end()
    {
        var minted = new StringWriter();
        await ToolCommand.RunAsync(["mint", "dev", "--actor", "actor-1", "--format", "env"], InProcessToolRunner.StartAsync, _ => null, Sign, TextReader.Null, minted, new StringWriter(), TestContext.Current.CancellationToken);
        var envFile = EnvFile(TestServer.Config());
        var credentialFile = Path.Combine(Directory.CreateTempSubdirectory("aw-cred").FullName, "dev.env");
        await File.WriteAllTextAsync(credentialFile, minted.ToString(), TestContext.Current.CancellationToken);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await ToolCommand.RunAsync(["get", "NOPE-1", "--env-file", envFile, "--env-file", credentialFile], InProcessToolRunner.StartAsync, _ => null, Sign, TextReader.Null, stdout, stderr, TestContext.Current.CancellationToken);

        minted.ToString().ShouldStartWith("Identity__Credential=");
        (stdout.ToString() + stderr).ShouldContain("not-found");
        code.ShouldBe(1);
    }

    [Fact]
    public async Task In_connection_mode_a_verb_without_token_or_as_runs_as_the_credential()
    {
        var config = TestServer.ConnectedConfig(TestTokens.Mint("default", "dev", "actor-1"));

        var (code, stdout, stderr) = await RunVerb(config, "get", "NOPE-1");

        stderr.ShouldNotContain("server takes identity");
        stderr.ShouldNotContain("invalid-token");
        (stdout + stderr).ShouldContain("not-found");
        code.ShouldBe(1);
    }

    private static Dictionary<string, string?> Signing(Dictionary<string, string?> config)
    {
        config["Session:PrivateKeyPath"] = TestKeys.Primary.EncryptedPrivateKeyPath;
        foreach (var (key, value) in TestKeys.PassphraseSettings) config[key] = value;
        return config;
    }

    private static string Sign(IReadOnlyList<string> serverArgs, TokenClaims claims) =>
        SignedTokenMinter.Ecdsa(
            Options.Create(new TokenOptions { PrivateKeyPath = TestKeys.Primary.PrivateKeyPath, Lifetime = TimeSpan.FromHours(1) }),
            TimeProvider.System).Mint(claims);

    private static Task<(int Code, string Out, string Err)> RunVerb(IDictionary<string, string?> config, params string[] verb) =>
        RunVerb(config, Sign, verb);

    private static async Task<(int Code, string Out, string Err)> RunVerb(IDictionary<string, string?> config, ToolCommand.Mint mint, params string[] verb)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await ToolCommand.RunAsync(
            [.. verb, "--env-file", EnvFile(config)],
            InProcessToolRunner.StartAsync,
            _ => null,
            mint,
            TextReader.Null,
            stdout,
            stderr,
            TestContext.Current.CancellationToken);
        return (code, stdout.ToString(), stderr.ToString());
    }
}
