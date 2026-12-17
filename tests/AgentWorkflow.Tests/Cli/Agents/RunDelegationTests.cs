using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli.Agents.Sessions;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents;

// aw run: one passphrase resolve, a root-signed grant, no secret reaching an agent (TC-R1, TC-R2, TC-R5, TC-R6).
public sealed class RunDelegationTests
{
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _clock = new(Start);

    private static IConfiguration Config(IDictionary<string, string?> extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Session:PrivateKeyPath"] = TestKeys.Primary.EncryptedPrivateKeyPath,
            ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private sealed class CountingSource(string passphrase) : IPassphraseSource
    {
        public int Reads { get; private set; }

        public char[]? Last { get; private set; }

        public Outcome<char[]> Read(string prompt)
        {
            Reads++;
            Last = passphrase.ToCharArray();
            return Outcome.Ok(Last);
        }
    }

    [Fact]
    public async Task TC_R1_the_passphrase_is_resolved_once_and_each_agent_gets_a_leaf_token()
    {
        var source = new CountingSource(TestKeys.Passphrase);
        using var credentials = new DelegatedRunCredentials(
            RunHost.OpenGrant(Config(new Dictionary<string, string?>()), "default", new HashSet<string> { "dev", "reviewer" }, source, _clock), _clock);
        var validator = SignedTokenValidator.Ecdsa(Options.Create(new TokenOptions { PublicKeyPath = TestKeys.Primary.PublicKeyPath }), _clock);

        var tokens = new List<string>();
        foreach (var (role, actor, item) in new[] { ("dev", "dev-1", "I-1"), ("dev", "dev-2", "I-2"), ("reviewer", "rev-1", "I-1") })
        {
            tokens.Add(((Outcome<string>.Ok)await credentials.IssueAsync(role, actor, item, TimeSpan.FromMinutes(31), CancellationToken.None)).Value);
        }

        source.Reads.ShouldBe(1);
        source.Last!.ShouldAllBe(c => c == '\0');
        validator.Validate(tokens[1]).ShouldBe(new TokenClaims("default", "dev", "dev-2", "I-2", Start + TimeSpan.FromMinutes(31)));
        validator.Validate(tokens[2]).Role.ShouldBe("reviewer");
    }

    [Fact]
    public void A_wrong_passphrase_opens_no_grant_and_the_message_holds_no_passphrase()
    {
        var thrown = Should.Throw<InvalidOperationException>(() =>
            RunHost.OpenGrant(Config(new Dictionary<string, string?>()), "default", new HashSet<string> { "dev" }, new CountingSource("wrong-pass"), _clock));

        thrown.Message.ShouldNotContain("wrong-pass");
    }

    [Fact]
    public void A_plaintext_signing_key_opens_no_grant()
    {
        var config = Config(new Dictionary<string, string?> { ["Session:PrivateKeyPath"] = TestKeys.Primary.PrivateKeyPath });

        Should.Throw<InvalidOperationException>(() =>
            RunHost.OpenGrant(config, "default", new HashSet<string> { "dev" }, new CountingSource(TestKeys.Passphrase), _clock));
    }

    [Fact]
    public void TC_R5_an_opted_in_passphrase_variable_is_never_inherited_by_an_agent()
    {
        var config = Config(new Dictionary<string, string?>
        {
            ["Session:Passphrase:From"] = "env",
            ["Session:Passphrase:Env"] = "MY_PASS_VAR",
            ["Run:Env:Allow:0"] = "MY_PASS_VAR",
            ["Run:Env:Allow:1"] = "EXTRA_OK",
        });

        var options = RunHost.SessionOptions(config);

        options.EnvAllowlist.ShouldNotContain("MY_PASS_VAR");
        options.EnvAllowlist.ShouldContain("EXTRA_OK");
        options.ServerEnv.Keys.ShouldAllBe(k => !k.Contains("Passphrase", StringComparison.OrdinalIgnoreCase));
        options.ServerArgs.ShouldAllBe(a => !a.Contains("MY_PASS_VAR"));
    }

    [Fact]
    public void TC_R6_an_opted_in_passphrase_file_directory_is_denied_and_its_path_is_not_passed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aw-pass-dir");
        var file = Path.Combine(dir, "pass.txt");
        var config = Config(new Dictionary<string, string?> { ["Session:Passphrase:From"] = "file", ["Session:Passphrase:File"] = file });

        var options = RunHost.SessionOptions(config);

        options.KeyDirectories.ShouldContain(Path.GetFullPath(dir));
        options.ServerArgs.ShouldAllBe(a => !a.Contains(file));
        options.ServerEnv.Values.ShouldAllBe(v => !v.Contains(file));
    }

    // TC-R2: the key the grant is opened from is a directory the agent is denied, whichever setting names it.
    [Fact]
    public void The_keys_dir_the_grant_is_opened_from_is_denied_to_the_agent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aw-run-keys");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["keys-dir"] = dir }).Build();

        RunHost.SessionOptions(config).KeyDirectories.ShouldContain(Path.GetFullPath(dir));
    }

    [Fact]
    public void An_explicit_private_key_directory_is_denied_to_the_agent()
    {
        var key = Path.Combine(Path.GetTempPath(), "aw-run-own", "mine.private.pem");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["private-key"] = key }).Build();

        RunHost.SessionOptions(config).KeyDirectories.ShouldContain(Path.GetDirectoryName(Path.GetFullPath(key))!);
    }

    [Fact]
    public void A_private_key_that_is_not_the_pair_of_the_public_key_opens_no_grant()
    {
        var config = Config(new Dictionary<string, string?> { ["Session:PublicKeyPath"] = TestKeys.Other.PublicKeyPath });

        var thrown = Should.Throw<InvalidOperationException>(() =>
            RunHost.OpenGrant(config, "default", new HashSet<string> { "dev" }, new CountingSource(TestKeys.Passphrase), _clock));

        thrown.Message.ShouldContain("is not the pair of");
    }

    [Fact]
    public void TC_R2_secret_named_settings_never_reach_the_server_environment()
    {
        var config = Config(new Dictionary<string, string?> { ["Server:Passphrase"] = "x", ["Server:Token"] = "y" });

        RunHost.SessionOptions(config).ServerEnv.Keys.ShouldAllBe(k => !k.Contains("Passphrase") && !k.Contains("Token"));
    }
}
