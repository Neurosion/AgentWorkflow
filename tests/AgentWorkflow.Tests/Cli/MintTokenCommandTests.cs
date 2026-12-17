using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Core.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// mint-token: prints an ES256-verifiable token to stdout, or an error to stderr.
// TC_M7 swaps the process-wide Console.Error to count the passphrase warning. Hosts of other test classes that opt into the env passphrase
// write the same warning there, so the class runs alone in a non-parallel collection.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleErrorCollection
{
    public const string Name = "Console.Error capture (serial)";
}

[Collection(ConsoleErrorCollection.Name)]
public sealed class MintTokenCommandTests
{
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

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void Help_flag_is_recognised(string flag) => MintTokenCommand.IsHelp(["mint-token", flag]).ShouldBeTrue();

    [Fact]
    public void Usage_names_the_flags_and_the_token_lifetime_setting()
    {
        MintTokenCommand.Usage.ShouldContain("--workflow");
        MintTokenCommand.Usage.ShouldContain("--roles");
        MintTokenCommand.Usage.ShouldContain("Session__Lifetime");
        MintTokenCommand.Usage.ShouldContain("--private-key");
        MintTokenCommand.Usage.ShouldContain("--keys-dir");
    }

    [Fact]
    public async Task Es256_mints_a_token_the_public_key_verifies()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(() => BuildHost(["--workflow", "default", "--role", "dev", "--actor", "dev-1"], Es256), stdout, stderr);

        exit.ShouldBe(0, stderr.ToString());
        var claims = SignedTokenValidator.Ecdsa(Options.Create(new TokenOptions { PublicKeyPath = TestKeys.Primary.PublicKeyPath }))
            .Validate(stdout.ToString().Trim());
        claims.Role.ShouldBe("dev");
        claims.Actor.ShouldBe("dev-1");
    }

    [Fact]
    public async Task Es256_without_a_private_key_fails_and_prints_no_token()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        using var empty = new TempDir();
        File.Copy(TestKeys.Primary.PublicKeyPath, Path.Combine(empty.Path, "lonely.public.pem"));

        var exit = await MintTokenCommand.RunAsync(
            () => BuildHost(["--workflow", "default", "--role", "dev", "--keys-dir", empty.Path], new() { ["Session:PublicKeyPath"] = Path.Combine(empty.Path, "lonely.public.pem") }),
            stdout, stderr);

        exit.ShouldBe(1);
        stdout.ToString().ShouldBeEmpty();
        stderr.ToString().ShouldContain(Path.Combine(empty.Path, "lonely.private.pem"));
    }

    // Another project's key under the workflow name must never be picked up for a recorded public key.
    [Fact]
    public async Task Es256_with_a_public_key_does_not_fall_back_to_the_workflow_named_key()
    {
        using var keys = new TempDir();
        File.Copy(TestKeys.Primary.PublicKeyPath, Path.Combine(keys.Path, "proj.public.pem"));
        File.Copy(TestKeys.Primary.PrivateKeyPath, Path.Combine(keys.Path, "default.private.pem"));

        var (exit, stderr) = await MintWith(["--workflow", "default", "--role", "dev", "--keys-dir", keys.Path], Path.Combine(keys.Path, "proj.public.pem"));

        exit.ShouldBe(1);
        stderr.ShouldContain(Path.Combine(keys.Path, "proj.private.pem"));
    }

    [Fact]
    public async Task Es256_refuses_a_private_key_that_is_not_the_pair_of_the_public_key()
    {
        var (exit, stderr) = await MintWith(["--workflow", "default", "--role", "dev", "--private-key", TestKeys.Other.PrivateKeyPath], TestKeys.Primary.PublicKeyPath);

        exit.ShouldBe(1);
        stderr.ShouldContain("is not the pair of");
        stderr.ShouldContain(TestKeys.Primary.PublicKeyPath);
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    public async Task Es256_refuses_a_workflow_name_that_leaves_the_keys_dir(string workflow)
    {
        using var keys = new TempDir();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(
            () => BuildHost(["--workflow", workflow, "--role", "dev", "--keys-dir", keys.Path], NoConfiguredKeys()), new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("plain file name");
    }

    [Fact]
    public async Task Es256_finds_the_private_key_next_to_the_public_key_setup_recorded()
    {
        using var keys = new TempDir();
        File.Copy(TestKeys.Primary.PublicKeyPath, Path.Combine(keys.Path, "proj.public.pem"));
        File.Copy(TestKeys.Primary.PrivateKeyPath, Path.Combine(keys.Path, "proj.private.pem"));

        var (exit, stderr) = await MintWith(["--workflow", "default", "--role", "dev"], Path.Combine(keys.Path, "proj.public.pem"));

        exit.ShouldBe(0, stderr);
    }

    [Fact]
    public async Task Es256_without_a_public_key_falls_back_to_the_workflow_named_key_in_keys_dir()
    {
        using var keys = new TempDir();
        File.Copy(TestKeys.Primary.PrivateKeyPath, Path.Combine(keys.Path, "default.private.pem"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(
            () => BuildHost(["--workflow", "default", "--role", "dev", "--keys-dir", keys.Path], NoConfiguredKeys()), stdout, stderr);

        exit.ShouldBe(0, stderr.ToString());
        stdout.ToString().ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Es256_private_key_flag_names_the_key()
    {
        var (exit, stderr) = await MintWith(["--workflow", "default", "--role", "dev", "--private-key", TestKeys.Primary.PrivateKeyPath], TestKeys.Primary.PublicKeyPath);

        exit.ShouldBe(0, stderr);
    }

    [Fact]
    public async Task Item_without_role_is_refused()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(() => BuildHost(["--workflow", "default", "--item", "PROJ-7"]), stdout, stderr);

        exit.ShouldBe(1);
        stdout.ToString().ShouldBeEmpty();
        stderr.ToString().ShouldContain("--item");
        stderr.ToString().ShouldContain("--role");
    }

    private static async Task<(int Exit, string Stderr)> MintWith(string[] args, string publicKeyPath)
    {
        var stderr = new StringWriter();
        var exit = await MintTokenCommand.RunAsync(
            () => BuildHost(args, new() { ["Session:PublicKeyPath"] = publicKeyPath }), new StringWriter(), stderr);
        return (exit, stderr.ToString());
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("aw-mint-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    // Blank (not absent): in-memory config outranks env vars, and EnvFileTests sets Session__PublicKeyPath process-wide.
    private static Dictionary<string, string?> NoConfiguredKeys() => new() { ["Session:PublicKeyPath"] = "", ["Session:PrivateKeyPath"] = "" };

    private static readonly Dictionary<string, string?> Es256 = new()
    {
        ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
        ["Session:PrivateKeyPath"] = TestKeys.Primary.PrivateKeyPath,
    };

    [Fact]
    public async Task Missing_workflow_prints_usage()
    {
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(() => BuildHost([]), new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("usage: mint-token");
    }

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

        var claims = Validator().Validate(token);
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
        var claims = Validator().Validate(stdout.ToString().Trim());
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
        var validator = Validator();
        foreach (var (role, token) in minted)
        {
            var claims = validator.Validate(token);
            claims.Role.ShouldBe(role);
            claims.Actor.ShouldBe($"run1-{role}");
        }
    }

    [Fact]
    public async Task An_item_rides_in_the_token()
    {
        var stdout = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(
            () => BuildHost(["--workflow", "default", "--role", "dev", "--actor", "dev-1", "--item", "PROJ-7"]), stdout, new StringWriter());

        exit.ShouldBe(0);
        Validator().Validate(stdout.ToString().Trim()).Item.ShouldBe("PROJ-7");
    }

    [Fact]
    public async Task A_token_without_an_item_has_none()
    {
        var stdout = new StringWriter();

        await MintTokenCommand.RunAsync(() => BuildHost(["--workflow", "default", "--role", "dev"]), stdout, new StringWriter());

        Validator().Validate(stdout.ToString().Trim()).Item.ShouldBeNull();
    }

    [Fact]
    public async Task Item_with_roles_is_a_usage_error()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(
            () => BuildHost(["--workflow", "default", "--roles", "dev,qa", "--item", "PROJ-7"]), stdout, stderr);

        exit.ShouldBe(1);
        stdout.ToString().ShouldBeEmpty();
        stderr.ToString().ShouldContain("--item");
        stderr.ToString().ShouldContain("usage: mint-token");
    }

    [Fact]
    public void Usage_names_the_item_flag() => MintTokenCommand.Usage.ShouldContain("--item");

    private static SignedTokenValidator Validator() => SignedTokenValidator.Ecdsa(Options.Create(new TokenOptions { PublicKeyPath = TestKeys.Primary.PublicKeyPath }));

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

    private static IHost BuildHost(string[] args, Dictionary<string, string?>? settings = null, IPassphraseSource? passphrase = null)
    {
        var builder = MintTokenHost.CreateBuilder(args);
        builder.Configuration.AddInMemoryCollection(settings ?? Es256);
        builder.Services.AddSingleton<IPassphraseSource>(passphrase ?? new Typed(Pass));
        return builder.Build();
    }

    private const string Pass = "unit-test passphrase";

    // Gives the passphrase and counts the prompts, like a person at the console.
    private sealed class Typed(string text) : IPassphraseSource
    {
        public int Prompts { get; private set; }

        public Outcome<char[]> Read(string prompt)
        {
            Prompts++;
            return Outcome.Ok(text.ToCharArray());
        }
    }

    // Encrypted P-256 key pairs on disk, one per test process; the second stands in for a foreign key.
    private sealed class TestKeys
    {
        public static readonly TestKeys Primary = Create("primary");

        public static readonly TestKeys Other = Create("other");

        public string PublicKeyPath { get; private init; } = "";

        public string PrivateKeyPath { get; private init; } = "";

        private static TestKeys Create(string name)
        {
            var dir = Directory.CreateTempSubdirectory("aw-enc-keys-").FullName;
            var pair = SigningKeys.Ensure(dir, name, new Typed(Pass));
            return new TestKeys { PublicKeyPath = pair.PublicKeyPath, PrivateKeyPath = pair.PrivateKeyPath };
        }
    }

    [Fact]
    public async Task TC_M1_the_passphrase_is_asked_once_for_many_roles_and_the_token_validates()
    {
        var typed = new Typed(Pass);
        var stdout = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(() => BuildHost(["--workflow", "default", "--roles", "dev,qa"], passphrase: typed), stdout, new StringWriter());

        exit.ShouldBe(0);
        typed.Prompts.ShouldBe(1);
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stdout.ToString())!.Count.ShouldBe(2);
    }

    [Fact]
    public async Task TC_M1_a_wrong_passphrase_prints_no_token_and_does_not_echo_it()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(() => BuildHost(["--workflow", "default", "--role", "dev"], passphrase: new Typed("zq9-not-it")), stdout, stderr);

        exit.ShouldBe(1);
        stdout.ToString().ShouldBeEmpty();
        stderr.ToString().ShouldNotContain("zq9-not-it");
    }

    [Fact]
    public async Task TC_M2_without_a_console_and_without_the_opt_in_nothing_is_minted_and_the_setting_is_named()
    {
        var noConsole = PassphraseSources.From(new PassphraseOptions(), new ConsolePassphrase(() => false), _ => { }, "Session").Value!;
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await MintTokenCommand.RunAsync(() => BuildHost(["--workflow", "default", "--role", "dev"], passphrase: noConsole), stdout, stderr);

        exit.ShouldBe(1);
        stdout.ToString().ShouldBeEmpty();
        stderr.ToString().ShouldContain("Session:Passphrase:From");
    }

    [Fact]
    public async Task TC_M3_with_the_env_opt_in_a_token_is_minted_without_a_console_and_the_key_stays_encrypted()
    {
        var variable = "AW_TEST_PASS_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, Pass);
        try
        {
            var before = File.ReadAllBytes(TestKeys.Primary.PrivateKeyPath);
            var settings = new Dictionary<string, string?>(Es256) { ["Session:Passphrase:From"] = "env", ["Session:Passphrase:Env"] = variable };
            var stdout = new StringWriter();

            var exit = await MintTokenCommand.RunAsync(() => BuildHostFromConfig(["--workflow", "default", "--role", "dev"], settings), stdout, new StringWriter());

            exit.ShouldBe(0);
            Validator().Validate(stdout.ToString().Trim()).Role.ShouldBe("dev");
            File.ReadAllBytes(TestKeys.Primary.PrivateKeyPath).ShouldBe(before);
            File.ReadAllText(TestKeys.Primary.PrivateKeyPath).ShouldStartWith("-----BEGIN ENCRYPTED PRIVATE KEY-----");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    // The tool verbs' host: Identity settings without a credential are signed with the operator's encrypted key.
    private static IHost ToolHostWith(Dictionary<string, string?> settings, IPassphraseSource? passphrase = null)
    {
        var builder = ToolHost.CreateBuilder([]);
        builder.Configuration.AddInMemoryCollection(settings);
        if (passphrase is not null) builder.Services.AddSingleton(passphrase);
        return builder.Build();
    }

    [Fact]
    public void TC_M7_a_tool_verb_with_a_role_and_no_credential_asks_for_the_passphrase_once_and_signs()
    {
        var typed = new Typed(Pass);
        using var host = ToolHostWith(Es256, typed);
        var signer = host.Services.GetRequiredService<AgentWorkflow.Composition.IIdentitySigner>();

        var first = signer.Sign(new AgentWorkflow.Composition.IdentityOptions { Role = "dev", Actor = "a1" });
        var second = signer.Sign(new AgentWorkflow.Composition.IdentityOptions { Role = "qa", Actor = "a1" });

        typed.Prompts.ShouldBe(1);
        Validator().Validate(first).Role.ShouldBe("dev");
        Validator().Validate(second).Role.ShouldBe("qa");
    }

    [Fact]
    public async Task TC_M7_a_tool_verb_with_a_minted_credential_never_reads_the_passphrase()
    {
        var stdout = new StringWriter();
        (await MintTokenCommand.RunAsync(() => BuildHost(["--workflow", "default", "--role", "dev", "--actor", "a1"]), stdout, new StringWriter())).ShouldBe(0);
        var typed = new Typed(Pass);
        var settings = new Dictionary<string, string?>(Es256) { ["Identity:Credential"] = stdout.ToString().Trim() };
        using var host = ToolHostWith(settings, typed);

        var identity = host.Services.GetRequiredService<IOptions<AgentWorkflow.Composition.IdentityOptions>>().Value;

        identity.Role.ShouldBe("dev");
        typed.Prompts.ShouldBe(0);
    }

    [Fact]
    public void TC_M7_with_the_env_opt_in_a_tool_verb_signs_without_a_prompt_and_warns_once()
    {
        var variable = "AW_TEST_PASS_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, Pass);
        var original = Console.Error;
        var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            var settings = new Dictionary<string, string?>(Es256) { ["Session:Passphrase:From"] = "env", ["Session:Passphrase:Env"] = variable };
            using var host = ToolHostWith(settings);
            var signer = host.Services.GetRequiredService<AgentWorkflow.Composition.IIdentitySigner>();

            signer.Sign(new AgentWorkflow.Composition.IdentityOptions { Role = "dev", Actor = "a1" });
            signer.Sign(new AgentWorkflow.Composition.IdentityOptions { Role = "dev", Actor = "a1" });
        }
        finally
        {
            Console.SetError(original);
            Environment.SetEnvironmentVariable(variable, null);
        }

        var warnings = captured.ToString().Split((char)10).Count(l => l.Contains(PassphraseOptions.Warning("env"), StringComparison.Ordinal));
        warnings.ShouldBe(1, captured.ToString());
    }

    [Fact]
    public void A_wrong_passphrase_does_not_poison_the_signer_the_next_call_asks_again()
    {
        var answers = new Queue<string>(["zq9-not-it", Pass]);
        using var host = ToolHostWith(Es256, new Sequence(answers));
        var signer = host.Services.GetRequiredService<AgentWorkflow.Composition.IIdentitySigner>();

        Should.Throw<Exception>(() => signer.Sign(new AgentWorkflow.Composition.IdentityOptions { Role = "dev", Actor = "a1" }));
        var token = signer.Sign(new AgentWorkflow.Composition.IdentityOptions { Role = "dev", Actor = "a1" });

        Validator().Validate(token).Role.ShouldBe("dev");
    }

    private sealed class Sequence(Queue<string> answers) : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => Outcome.Ok(answers.Dequeue().ToCharArray());
    }

    // The host as shipped: the passphrase source comes from the settings alone.
    private static IHost BuildHostFromConfig(string[] args, Dictionary<string, string?> settings)
    {
        var builder = MintTokenHost.CreateBuilder(args);
        builder.Configuration.AddInMemoryCollection(settings);
        return builder.Build();
    }

    [Fact]
    public void TC_M1_the_console_reads_without_echo()
    {
        var keys = new Queue<ConsoleKeyInfo>(
        [
            new('a', ConsoleKey.A, false, false, false),
            new('b', ConsoleKey.B, false, false, false),
            new('\b', ConsoleKey.Backspace, false, false, false),
            new('c', ConsoleKey.C, false, false, false),
            new('\r', ConsoleKey.Enter, false, false, false),
        ]);
        var echoed = new StringWriter();

        var read = new ConsolePassphrase(() => true, keys.Dequeue, echoed).Read("Signing key passphrase: ");

        new string(read.Value!).ShouldBe("ac");
        echoed.ToString().ShouldBe("Signing key passphrase: " + Environment.NewLine);
    }

    [Fact]
    public void TC_M2_a_console_without_a_terminal_refuses_with_no_console()
    {
        var read = new ConsolePassphrase(() => false).Read("p");

        read.IsOk.ShouldBeFalse();
        read.Violation!.Code.ShouldBe(PassphraseSources.NoConsole);
    }
}
