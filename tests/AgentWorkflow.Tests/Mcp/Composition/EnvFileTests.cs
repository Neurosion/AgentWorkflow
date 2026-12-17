using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shouldly;
using AgentWorkflow.Application;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Tests.Mcp.Composition;

// Sets Session__* env vars process-wide; any host built meanwhile (mint-token tests) would read them. Runs alone.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EnvFileCollection
{
    public const string Name = "env-file";
}

// --env-file: one KEY=VALUE file any AI tool can point the server at; it overrides real env vars, the command line still wins.
[Collection(EnvFileCollection.Name)]
public sealed class EnvFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-envfile").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static IConfigurationRoot Cli(params string[] args) => new ConfigurationBuilder().AddCommandLine(args).Build();

    [Fact]
    public void Env_file_paths_are_the_bare_key_then_the_indexed_keys_in_order_skipping_gaps_and_blanks() =>
        HostBuilders.EnvFilePaths(Cli("--env-file", "base.env", "--env-file:2", "c.env", "--env-file:0", "a.env", "--env-file:5", "", "--env-file:7", "d.env"))
            .ShouldBe(["base.env", "a.env", "c.env", "d.env"]);

    [Fact]
    public void Env_file_paths_are_empty_without_the_key() => HostBuilders.EnvFilePaths(Cli()).ShouldBeEmpty();

    [Fact]
    public void Source_of_names_the_last_env_file_that_defines_the_key()
    {
        var first = Path.Combine(_dir, "first.env");
        var second = Path.Combine(_dir, "second.env");
        var third = Path.Combine(_dir, "third.env");
        File.WriteAllText(first, "Aw_Layer_Key=1\nAw_Only_First=1\n");
        File.WriteAllText(second, "Aw_Layer_Key=2\n");
        File.WriteAllText(third, "Other=3\n");
        var config = Cli("--env-file:0", first, "--env-file:1", second, "--env-file:2", third);

        HostBuilders.SourceOf(config, "Aw_Layer_Key").ShouldBe($"env file {second}");
        HostBuilders.SourceOf(config, "Aw_Only_First").ShouldBe($"env file {first}");
    }

    [Fact]
    public void Parses_pairs_skipping_comments_blanks_and_junk_and_unquotes()
    {
        var values = EnvFile.Parse(["# c", "", "A__B=1", " C = \"two words\" ", "D='x'", "no equals", "=novalue", "E=a=b"]);

        values.ShouldBe(new Dictionary<string, string?> { ["A__B"] = "1", ["C"] = "two words", ["D"] = "x", ["E"] = "a=b" }, ignoreOrder: true);
    }

    [Fact]
    public void Format_round_trips_through_parse()
    {
        var values = new Dictionary<string, string?> { ["Store__Kind"] = "file", ["Session__Lifetime"] = "08:00:00", ["Session__PublicKeyPath"] = "/keys/default.public.pem" };

        EnvFile.Parse(EnvFile.Format(values, ["header"]).Split('\n')).ShouldBe(values, ignoreOrder: true);
    }

    [Fact]
    public void Missing_file_names_the_path()
    {
        var path = Path.Combine(_dir, "nope.env");

        Should.Throw<FileNotFoundException>(() => HostBuilders.Create(["--env-file", path])).Message.ShouldContain(path);
    }

    [Fact]
    public void File_values_load_but_command_line_wins()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, "Store__Kind=file\nSession__Lifetime=08:00:00\n");

        var config = HostBuilders.Create(["--env-file", path, "--Store:Kind", "obsidian"]).Configuration;

        config["Session:Lifetime"].ShouldBe("08:00:00");
        config["Store:Kind"].ShouldBe("obsidian");
    }

    [Fact]
    public void Env_file_sits_just_above_unprefixed_environment_variables()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, "A=1\n");
        IConfigurationBuilder config = HostBuilders.Create(["--env-file", path]).Configuration;

        var sources = config.Sources.ToList();
        var memory = sources.FindLastIndex(s => s is Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData: not null } m && m.InitialData.Any(p => p.Key == "A"));
        var env = sources.FindLastIndex(s => s is Microsoft.Extensions.Configuration.EnvironmentVariables.EnvironmentVariablesConfigurationSource { Prefix: null or "" });

        memory.ShouldBe(env + 1);
    }

    [Fact]
    public void Env_file_overrides_a_process_env_var_for_every_key_it_defines()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, $"{PublicKey}=/from/file.pem\n");
        using var _ = EnvVar.Set(PublicKey, "/from/env.pem");

        HostBuilders.Create(["--env-file", path]).Configuration["Session:PublicKeyPath"].ShouldBe("/from/file.pem");
    }

    [Fact]
    public void Without_env_file_a_process_env_var_applies()
    {
        using var _ = EnvVar.Set(PublicKey, "/from/env.pem");

        HostBuilders.Create([]).Configuration["Session:PublicKeyPath"].ShouldBe("/from/env.pem");
    }

    [Fact]
    public void Env_var_the_file_does_not_define_still_applies()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, "A=1\n");
        using var _ = EnvVar.Set(PublicKey, "/from/env.pem");

        HostBuilders.Create(["--env-file", path]).Configuration["Session:PublicKeyPath"].ShouldBe("/from/env.pem");
    }

    [Fact]
    public void Key_source_names_the_file_or_env_var_never_the_value()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, $"{PublicKey}=/from/file.pem\n");
        using var _ = EnvVar.Set(PublicKey, "/from/env.pem");

        var withFile = HostBuilders.Create(["--env-file", path]).Configuration;
        var withoutFile = HostBuilders.Create([]).Configuration;

        HostBuilders.SourceOf(withFile, PublicKey).ShouldBe($"env file {Path.GetFullPath(path)}");
        HostBuilders.SourceOf(withoutFile, PublicKey).ShouldBe($"env var {PublicKey}");
    }

    private const string PublicKey = "Session__PublicKeyPath";

    [Fact]
    public void Command_line_key_beats_the_env_file_key()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, $"{PublicKey}=/from/file.pem\n");

        HostBuilders.Create(["--env-file", path, "--Session:PublicKeyPath", "/from/cli.pem"]).Configuration["Session:PublicKeyPath"].ShouldBe("/from/cli.pem");
    }

    [Fact]
    public void Command_line_key_beats_the_env_file_key_for_the_mint_host_too()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, $"{PublicKey}=/from/file.pem\n");

        MintTokenHost.CreateBuilder(["--env-file", path, "--Session:PublicKeyPath", "/from/cli.pem"]).Configuration["Session:PublicKeyPath"].ShouldBe("/from/cli.pem");
    }

    [Fact]
    public void Source_names_the_command_line_when_it_holds_the_key_even_beside_an_env_file()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, $"{PublicKey}=/from/file.pem\n");
        var config = HostBuilders.Create(["--env-file", path, "--Session:PublicKeyPath", "/from/cli.pem"]).Configuration;

        HostBuilders.SourceOf(config, PublicKey).ShouldBe("command line");
        HostBuilders.SourceOf(config, "Session__Lifetime").ShouldNotBe("command line");
    }

    [Fact]
    public void Source_without_any_origin_is_configuration()
    {
        using var _ = EnvVar.Set(PublicKey, null);

        HostBuilders.SourceOf(HostBuilders.Create([]).Configuration, PublicKey).ShouldBe("configuration");
    }

    [Fact]
    public void Source_of_a_configuration_that_is_not_a_root_falls_back_without_throwing()
    {
        using var _ = EnvVar.Set(PublicKey, null);
        var section = new ConfigurationBuilder().AddCommandLine(["--Session:PublicKeyPath", "/from/cli.pem"]).Build().GetSection("Session");

        HostBuilders.SourceOf(section, PublicKey).ShouldBe("configuration");
    }

    [Fact]
    public void Bad_signature_names_the_command_line_when_a_command_line_key_won_over_the_env_file()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, $"{PublicKey}={TestKeys.Other.PublicKeyPath}\n");
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["workflowId"] = "default", ["role"] = "dev" },
            SigningCredentials = TestKeys.Other.Signing(),
            Expires = DateTime.UtcNow.AddHours(1),
        });

        using var server = ServerValidationHost(["--env-file", path, "--Session:PublicKeyPath", TestKeys.Primary.PublicKeyPath]);
        var failure = Should.Throw<InvalidTokenException>(() => server.Services.GetRequiredService<ITokenValidator>().Validate(token));

        failure.Message.ShouldContain("; server key from command line");
        failure.Message.ShouldNotContain("env file");
        failure.Message.ShouldNotContain(TestKeys.Primary.PublicKeyPath);
    }

    [Fact]
    public void Key_source_is_not_bound_from_configuration_or_environment()
    {
        var inMemory = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
            ["Session:PublicKeySource"] = "x",
        }).Build();
        using var __ = EnvVar.Set(PublicKey, TestKeys.Primary.PublicKeyPath);
        using var ___ = EnvVar.Set("Session__PublicKeySource", "x");
        var fromEnv = HostBuilders.Create([]).Configuration;

        foreach (var config in new IConfiguration[] { inMemory, fromEnv })
        {
            using var provider = new ServiceCollection().AddTokenValidation(config.GetSection("Session")).BuildServiceProvider();

            provider.GetRequiredService<IOptions<TokenOptions>>().Value.PublicKeySource.ShouldBe("");
        }
    }

    [Fact]
    public void Bad_signature_names_the_env_file_not_the_key_path()
    {
        var path = Path.Combine(_dir, "local.env");
        File.WriteAllText(path, $"{PublicKey}={TestKeys.Other.PublicKeyPath}\n");
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["workflowId"] = "default", ["role"] = "dev" },
            SigningCredentials = TestKeys.Primary.Signing(),
            Expires = DateTime.UtcNow.AddHours(1),
        });

        using var server = ServerValidationHost(["--env-file", path]);
        var failure = Should.Throw<InvalidTokenException>(() => server.Services.GetRequiredService<ITokenValidator>().Validate(token));

        failure.Message.ShouldContain($"env file {Path.GetFullPath(path)}");
        failure.Message.ShouldNotContain(TestKeys.Other.PublicKeyPath);
    }

    // Same wiring as ServerComposition: AddTokenValidation over the Session section, then the key's source named.
    private static IHost ServerValidationHost(string[] args)
    {
        var builder = HostBuilders.Create(args);
        builder.Services.AddTokenValidation(builder.Configuration.GetSection(WorkflowComposition.SessionSection));
        HostBuilders.NamePublicKeySource(builder.Services, builder.Configuration);
        return builder.Build();
    }

    private sealed class EnvVar : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        private EnvVar(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public static EnvVar Set(string name, string? value) => new(name, value);

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }
}
