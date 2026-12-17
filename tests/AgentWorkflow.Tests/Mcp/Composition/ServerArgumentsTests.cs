using AgentWorkflow.Mcp.Composition;
using Shouldly;

namespace AgentWorkflow.Tests.Mcp.Composition;

// `dnx AgentWorkflow.Mcp -- mint-token ...` used to start a silent server; the command belongs to AgentWorkflow.Cli.
public sealed class ServerArgumentsTests
{
    [Theory]
    [InlineData("mint-token", "--workflow", "lean")]
    [InlineData("--env-file", "x.env", "mint-token")]
    [InlineData("run")]
    public void A_bare_command_word_is_reported(params string[] args) =>
        ServerArguments.MisplacedCommand(args).ShouldBe(args.First(a => a is "mint-token" or "run"));

    [Theory]
    [InlineData]
    [InlineData("--env-file", "x.env")]
    [InlineData("/env-file", "x.env")]
    [InlineData("--Store:Kind=file", "Session:Lifetime=1")]
    [InlineData("Store:Kind=obsidian", "--env-file", @"C:\a b\local.env")]
    public void Configuration_arguments_start_the_server(params string[] args) =>
        ServerArguments.MisplacedCommand(args).ShouldBeNull();

    [Fact]
    public void The_message_names_the_cli_package_and_the_command()
    {
        var message = ServerArguments.Message("mint-token", ["mint-token", "--workflow", "lean"]);
        message.ShouldContain("AgentWorkflow.Cli");
        message.ShouldContain("aw mint-token");
        message.ShouldContain("-- mint-token --workflow lean");
    }
}
