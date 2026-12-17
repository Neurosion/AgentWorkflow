using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Application.Tools;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Tool;
using AgentWorkflow.Composition;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// tools / call / verbs: arguments bind from the tool's input schema, the identity comes from the Identity settings.
public sealed class ToolCommandTests
{
    private static readonly JsonElement GetSchema = Schema("""{"properties":{"item":{"type":"string"},"includeTerminal":{"type":"boolean"},"token":{"type":"string"}},"required":["item","token"]}""");

    private static readonly JsonElement QuerySchema = Schema("""{"properties":{"fields":{"type":["object","null"]},"tags":{"type":["array","null"]},"ready":{"type":"boolean"},"token":{"type":"string"}},"required":["token"]}""");

    private static readonly JsonElement SubmitSchema = Schema("""{"properties":{"item":{"type":"string"},"output":{},"token":{"type":"string"}},"required":["item","output","token"]}""");

    [Theory]
    [InlineData("tools", true)]
    [InlineData("call", true)]
    [InlineData("mint", true)]
    [InlineData("get", true)]
    [InlineData("claim", true)]
    [InlineData("plans", true)]
    [InlineData("resolve-plan", true)]
    [InlineData("resume-plans", true)]
    [InlineData("run", false)]
    [InlineData("mint-token", false)]
    public void Matches_only_its_own_commands(string first, bool expected) => ToolCommand.Matches([first]).ShouldBe(expected);

    // TC-C1
    [Theory]
    [InlineData("plans", "list_pending_plans")]
    [InlineData("resolve-plan", "resolve_plan")]
    [InlineData("resume-plans", "resume_plans")]
    public void The_plan_recovery_verbs_are_aliases_of_their_tools(string verb, string tool) => ToolVerbs.Aliases[verb].ShouldBe(tool);

    // TC-C1: `aw resolve-plan <id> adopt|discard` fills planId then resolution, with no flags.
    [Fact]
    public void Resolve_plan_takes_the_plan_id_then_the_resolution_positionally()
    {
        var schema = Schema("""{"properties":{"planId":{"type":"string"},"resolution":{"type":"string"},"token":{"type":"string"}},"required":["planId","resolution","token"]}""");

        var bound = ArgumentBinder.Bind(schema, ["plan-1", "discard"], NoRead);

        bound.Error.ShouldBeNull();
        bound.Arguments!["planId"]!.GetValue<string>().ShouldBe("plan-1");
        bound.Arguments["resolution"]!.GetValue<string>().ShouldBe("discard");
    }

    [Fact]
    public void Positional_fills_the_first_required_parameter_and_flags_are_typed()
    {
        var bound = ArgumentBinder.Bind(GetSchema, ["AW-1", "--include-terminal"], NoRead);

        bound.Error.ShouldBeNull();
        bound.Arguments!["item"]!.GetValue<string>().ShouldBe("AW-1");
        bound.Arguments["includeTerminal"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public void Repeated_object_and_array_flags_accumulate()
    {
        var bound = ArgumentBinder.Bind(QuerySchema, ["--fields", "type=task", "--fields=status=backlog", "--tags", "a", "--tags", "b", "--ready", "false"], NoRead);

        bound.Arguments!["fields"]!["status"]!.GetValue<string>().ShouldBe("backlog");
        bound.Arguments["fields"]!["type"]!.GetValue<string>().ShouldBe("task");
        bound.Arguments["tags"]!.AsArray().Select(t => t!.GetValue<string>()).ShouldBe(["a", "b"]);
        bound.Arguments["ready"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public void At_sign_reads_the_value_and_untyped_parameters_parse_as_json()
    {
        var bound = ArgumentBinder.Bind(SubmitSchema, ["AW-1", "--output", "@-"], path => path == "-" ? """{"verdict":"approved"}""" : "");

        bound.Arguments!["output"]!["verdict"]!.GetValue<string>().ShouldBe("approved");
    }

    [Theory]
    [InlineData("--nope", "unknown option --nope")]
    [InlineData("--item", "--item needs a value")]
    public void Bad_input_is_an_error_not_an_exception(string arg, string message) =>
        ArgumentBinder.Bind(GetSchema, [arg], NoRead).Error!.ShouldContain(message);

    [Fact]
    public void Missing_required_parameter_is_left_to_the_shared_argument_check() =>
        ArgumentBinder.Bind(GetSchema, [], NoRead).Error.ShouldBeNull();

    [Fact]
    public async Task A_verb_calls_its_tool_with_the_token_injected()
    {
        var client = new FakeClient(new ToolSpec("get_item", "Get.", GetSchema), new ToolReply(false, "{\"id\":\"AW-1\"}"))
        {
            Identity = new IdentityOptions { Credential = "tok" },
        };
        var (code, stdout, _) = await Run(client, "get", "AW-1");

        code.ShouldBe(0);
        stdout.ShouldContain("AW-1");
        client.Called.ShouldBe("get_item");
        client.Arguments!["item"]!.GetValue<string>().ShouldBe("AW-1");
        client.Arguments["token"]!.GetValue<string>().ShouldBe("tok");
    }

    [Fact]
    public async Task Call_accepts_kebab_tool_names_and_a_tool_error_exits_1_on_stderr()
    {
        var client = new FakeClient(new ToolSpec("get_item", "Get.", GetSchema), new ToolReply(true, "{\"code\":\"not-found\"}"));
        var (code, stdout, stderr) = await Run(client, "call", "get-item", "AW-9");

        code.ShouldBe(1);
        stdout.ShouldBeEmpty();
        stderr.ShouldContain("not-found");
    }

    [Fact]
    public async Task Unknown_tool_lists_the_available_ones()
    {
        var (code, _, stderr) = await Run(new FakeClient(new ToolSpec("get_item", "Get.", GetSchema), new ToolReply(false, "")), "call", "nope");

        code.ShouldBe(2);
        stderr.ShouldContain("get_item");
    }

    [Fact]
    public async Task Tools_lists_names_and_parameters_without_the_token()
    {
        var (code, stdout, _) = await Run(new FakeClient(new ToolSpec("get_item", "Get one item. More.", GetSchema), new ToolReply(false, "")), "tools");

        code.ShouldBe(0);
        stdout.ShouldContain("get_item  Get one item.");
        stdout.ShouldContain("--item <string> (required)");
        stdout.ShouldNotContain("--token");
    }

    [Fact]
    public void Agent_server_starts_from_the_mcp_package_unless_the_env_file_names_another_launch()
    {
        var dnx = Launch([]);
        dnx.Command.ShouldBe("dotnet");
        dnx.Args.ShouldBe(["dnx", "AgentWorkflow.Mcp", "--prerelease", "--yes", "--"]);

        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, ["Run__Server__Command=/opt/mcp/AgentWorkflow.Mcp", "Run__Server__Args__0=--flag"]);
            var overridden = Launch(["--env-file", file]);
            overridden.Command.ShouldBe("/opt/mcp/AgentWorkflow.Mcp");
            overridden.Args.ShouldBe(["--flag"]);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Mint_prints_one_bare_token_or_a_role_map()
    {
        var client = new FakeClient(new ToolSpec("get_item", "Get.", GetSchema), new ToolReply(false, ""));

        (await Run(client, "mint", "dev", "--actor", "jo")).Out.Trim().ShouldBe("tok-dev-jo-dev");
        JsonNode.Parse((await Run(client, "mint", "dev,human")).Out)!["human"]!.GetValue<string>().ShouldStartWith("tok-human-");
        (await Run(client, "mint")).Code.ShouldBe(2);
    }

    [Fact]
    public async Task Mint_format_env_prints_the_credential_line_for_one_role()
    {
        var client = new FakeClient(new ToolSpec("get_item", "Get.", GetSchema), new ToolReply(false, ""));

        var one = await Run(client, "mint", "human", "--actor", "jo", "--format", "env");
        var many = await Run(client, "mint", "dev,human", "--format", "env");
        var unknown = await Run(client, "mint", "human", "--format", "json");

        one.Out.Trim().ShouldBe("Identity__Credential=tok-human-jo-human");
        many.Code.ShouldBe(2);
        many.Err.ShouldContain("--format env takes one role");
        unknown.Code.ShouldBe(2);
    }

    [Fact]
    public async Task Identity_command_line_settings_reach_the_host_configuration()
    {
        IReadOnlyList<string>? seen = null;
        var client = new FakeClient(new ToolSpec("get_item", "Get.", GetSchema), new ToolReply(false, "{}"));

        await ToolCommand.RunAsync(["get", "AW-1", "--Identity:Role", "dev", "--Identity:Actor=jo", "--env-file", "x.env"], (a, _) => { seen = a; return Task.FromResult<IToolRunner>(client); }, _ => null, (_, _) => "t", TextReader.Null, new StringWriter(), new StringWriter(), CancellationToken.None);

        seen.ShouldBe(["--env-file:0", "x.env", "--Identity:Role", "dev", "--Identity:Actor=jo"]);
        client.Arguments!.ContainsKey("Identity:Role").ShouldBeFalse();
    }

    [Theory]
    [InlineData("Workflow", "other", "workflow", "default")]
    [InlineData("Actor", "bob", "actor", "jo-dev")]
    [InlineData("Item", "STORY-2", "item", "STORY-1")]
    public void Each_claim_conflicts_by_name(string setting, string value, string label, string claim)
    {
        var options = new IdentityOptions();
        typeof(IdentityOptions).GetProperty(setting)!.SetValue(options, value);

        options.ConflictWith(new TokenClaims("default", "dev", "jo-dev", "STORY-1"))
            .ShouldBe($"Identity:{setting} is '{value}' but the credential already fixes {label} '{claim}'; it cannot be overridden");
    }

    [Fact]
    public void A_setting_the_credential_leaves_open_is_not_a_conflict() =>
        new IdentityOptions { Item = "STORY-1" }.ConflictWith(new TokenClaims("default", "dev", "jo-dev")).ShouldBeNull();

    [Fact]
    public void A_setting_equal_to_a_claim_is_not_a_conflict() =>
        new IdentityOptions { Role = "dev", Actor = "jo-dev" }.ConflictWith(new TokenClaims("default", "dev", "jo-dev")).ShouldBeNull();

    [Fact]
    public async Task Env_files_repeat_and_layer_later_over_earlier()
    {
        IReadOnlyList<string>? seen = null;
        var client = new FakeClient(new ToolSpec("get_item", "Get.", GetSchema), new ToolReply(false, "{}"));
        await ToolCommand.RunAsync(["get", "AW-1", "--env-file", "a.env", "--env-file", "b.env"], (a, _) => { seen = a; return Task.FromResult<IToolRunner>(client); }, k => k == "AW_ENV_FILE" ? "base.env" : null, (_, _) => "t", TextReader.Null, new StringWriter(), new StringWriter(), CancellationToken.None);

        seen.ShouldBe(["--env-file:0", "base.env", "--env-file:1", "a.env", "--env-file:2", "b.env"]);

        var dir = Directory.CreateTempSubdirectory("aw-layers").FullName;
        File.WriteAllLines(Path.Combine(dir, "a.env"), ["Identity__Role=dev", "Identity__Actor=first"]);
        File.WriteAllLines(Path.Combine(dir, "b.env"), ["Identity__Actor=second"]);
        var settings = CliIdentity.Settings(["--env-file:0", Path.Combine(dir, "a.env"), "--env-file:1", Path.Combine(dir, "b.env")]);
        (settings.Role, settings.Actor).ShouldBe(("dev", "second"));
    }

    // Same layering as the hosts: env vars, then --env-file.
    private static McpLaunch Launch(string[] serverArgs)
    {
        var configuration = new ConfigurationManager();
        configuration.AddEnvironmentVariables();
        configuration.AddCommandLine(serverArgs);
        HostBuilders.AddEnvFile(configuration);
        return McpLaunch.From(configuration);
    }

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string NoRead(string path) => throw new IOException($"unexpected read of {path}");

    private static async Task<(int Code, string Out, string Err)> Run(FakeClient client, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await ToolCommand.RunAsync(args, (_, _) => Task.FromResult<IToolRunner>(client), _ => null, (_, claims) => $"tok-{claims.Role}-{claims.Actor}", TextReader.Null, stdout, stderr, CancellationToken.None);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private sealed class FakeClient(ToolSpec spec, ToolReply reply) : IToolRunner
    {
        public IdentityOptions Identity { get; init; } = new();


        public string? Called { get; private set; }

        public JsonObject? Arguments { get; private set; }

        public Task<IReadOnlyList<ToolSpec>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ToolSpec>>([spec]);

        public Task<ToolReply> CallAsync(string name, JsonObject arguments, CancellationToken ct)
        {
            (Called, Arguments) = (name, arguments);
            return Task.FromResult(reply);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
