using AgentWorkflow.Infrastructure.Security;
using AgentWorkflow.Mcp.Cli;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Cli;

// mint-token: prints an HmacTokenValidator-verifiable token to stdout, or an error to stderr.
public sealed class MintTokenCommandTests
{
    private const string Secret = "test-only-mint-token-secret-not-for-production-use-32+chars";

    [Theory]
    [InlineData(new[] { "mint-token" }, true)]
    [InlineData(new[] { "mint-token", "--workflow", "default" }, true)]
    [InlineData(new[] { "hook", "pre-tool-use" }, false)]
    [InlineData(new string[] { }, false)]
    public void Matches_only_the_mint_token_verb(string[] args, bool expected) =>
        MintTokenCommand.Matches(args).ShouldBe(expected);

    [Fact]
    public void Options_strips_the_leading_verb() =>
        MintTokenCommand.Options(["mint-token", "--workflow", "default"]).ShouldBe(["--workflow", "default"]);

    [Fact]
    public async Task Prints_a_token_the_validator_accepts()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(
            () => BuildHost(["--workflow", "default", "--role", "dev", "--actor", "dev-1"]), stdout, stderr);

        exit.ShouldBe(0);
        stderr.ToString().ShouldBeEmpty();
        var token = stdout.ToString().Trim();

        var claims = new HmacTokenValidator(Options.Create(new TokenOptions { TokenSecret = Secret })).Validate(token);
        claims.WorkflowId.ShouldBe("default");
        claims.Role.ShouldBe("dev");
        claims.Actor.ShouldBe("dev-1");
    }

    [Fact]
    public async Task Role_and_actor_are_optional()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(() => BuildHost(["--workflow", "default"]), stdout, stderr);

        exit.ShouldBe(0);
        var claims = new HmacTokenValidator(Options.Create(new TokenOptions { TokenSecret = Secret })).Validate(stdout.ToString().Trim());
        claims.WorkflowId.ShouldBe("default");
        claims.Role.ShouldBeNull();
        claims.Actor.ShouldBeNull();
    }

    [Fact]
    public async Task Roles_mints_one_token_per_role_with_its_own_actor()
    {
        var stdout = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(
            () => BuildHost(["--workflow", "default", "--roles", "dev,qa", "--actor", "run1"]), stdout, new StringWriter());

        exit.ShouldBe(0);
        var minted = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stdout.ToString())!;
        minted.Keys.ShouldBe(["dev", "qa"], ignoreOrder: true);
        var validator = new HmacTokenValidator(Options.Create(new TokenOptions { TokenSecret = Secret }));
        foreach (var (role, token) in minted)
        {
            var claims = validator.Validate(token);
            claims.Role.ShouldBe(role);
            claims.Actor.ShouldBe($"run1-{role}");
        }
    }

    [Fact]
    public async Task Missing_workflow_fails_without_starting_the_host()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(() => BuildHost([]), stdout, stderr);

        exit.ShouldBe(1);
        stdout.ToString().ShouldBeEmpty();
        stderr.ToString().ShouldContain("--workflow");
    }

    private static IHost BuildHost(string[] args)
    {
        var builder = MintTokenHost.CreateBuilder(args);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Session:TokenSecret"] = Secret });
        return builder.Build();
    }
}
