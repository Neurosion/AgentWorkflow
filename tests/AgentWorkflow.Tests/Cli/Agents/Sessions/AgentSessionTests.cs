using AgentWorkflow.Core.Contracts;
using System.Text.Json;
using AgentWorkflow.Cli.Orchestration.Ports;
using AgentWorkflow.Cli.Agents.Sessions;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace AgentWorkflow.Tests.Cli.Agents.Sessions;

// Every case goes through the factory (production path) and inspects what a child process or a disk scan would see.
public sealed class AgentSessionTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private const string OtherAgentsToken = "OTHER.AGENTS.TOKEN";

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aw-session-tests-" + Guid.NewGuid().ToString("N"));

    private readonly Dictionary<string, string> _parentEnv = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PATH"] = "/usr/bin",
        ["HOME"] = "/home/agent",
        ["Session__PrivateKeyPath"] = "/keys/private.pem",
        ["Identity__Credential"] = OtherAgentsToken,
        ["Obsidian__ApiKey"] = "vault-key",
    };

    public AgentSessionTests()
    {
        _credentials = new DelegatedRunCredentials(RunGrants.Root(Start), _clock);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        _credentials.Dispose();
        Directory.Delete(_root, true);
    }

    private readonly DelegatedRunCredentials _credentials;

    // The agent's server trusts the root public key only; the chain in the token does the rest.
    private SignedTokenValidator Validator() => SignedTokenValidator.Ecdsa(
        Options.Create(new TokenOptions { PublicKeyPath = TestKeys.Primary.PublicKeyPath }), _clock);

    private AgentSessionFactory Factory(AgentSessionOptions? options = null, TimeProvider? time = null) =>
        new(options ?? SessionOptions(), name => _parentEnv.GetValueOrDefault(name), time);

    private sealed class CountingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public int Created { get; private set; }

        public int Disposed { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Created++;
            return new Tracked(base.CreateTimer(callback, state, dueTime, period), this);
        }

        private sealed class Tracked(ITimer inner, CountingClock owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                owner.Disposed++;
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    // A handle another process would hold: delete fails while it is open (Windows).
    private static FileStream Hold(AgentSession session) =>
        new(session.McpConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    private AgentSessionOptions SessionOptions() => new(
        "aw",
        ["--stdio"],
        new Dictionary<string, string> { ["Workflows__default__Path"] = "/wf.yaml", ["Session__PublicKeyPath"] = "/keys/public.pem" },
        ["PATH", "HOME"],
        ["/keys"],
        _root);

    private async Task<AgentLaunch> LaunchAsync(string item = "ITEM-1", string role = "dev", string actor = "dev-1")
    {
        var issued = await _credentials.IssueAsync(role, actor, item, TimeSpan.FromMinutes(31), CancellationToken.None);
        var credential = ((Outcome<string>.Ok)issued).Value;
        return new AgentLaunch(item, role, actor, credential, "do the work", new AgentLimits(null, null, null), _root);
    }

    private AgentSession Create(AgentLaunch launch, AgentSessionOptions? options = null) =>
        ((Outcome<AgentSession>.Ok)Factory(options).Create(launch)).Value;

    private static JsonElement Server(AgentSession session) =>
        JsonDocument.Parse(File.ReadAllText(session.McpConfigPath)).RootElement.GetProperty("mcpServers").GetProperty("agentworkflow");

    private static string[] ServerArgs(AgentSession session) =>
        Server(session).GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray();

    private IEnumerable<string> AllFileText() =>
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(File.ReadAllText);

    [Fact]
    public async Task The_credential_names_the_agent_and_expires_at_the_cap_plus_grace()
    {
        var launch = await LaunchAsync();

        using var session = Create(launch);

        var claims = Validator().Validate(launch.Credential);

        claims.ShouldBe(new TokenClaims("default", "dev", "dev-1", "ITEM-1", Start + TimeSpan.FromMinutes(31)));
    }

    [Fact]
    public async Task A_lifetime_that_is_not_positive_issues_nothing()
    {
        var issued = await _credentials.IssueAsync("dev", "dev-1", "ITEM-1", TimeSpan.Zero, CancellationToken.None);

        issued.ShouldBeOfType<Outcome<string>.Failed>();
    }

    [Fact]
    public async Task The_child_environment_is_the_allowlist_plus_its_own_credential_only()
    {
        var launch = await LaunchAsync();

        using var session = Create(launch);

        session.ChildEnvironment.ShouldBe(new Dictionary<string, string>
        {
            ["PATH"] = "/usr/bin",
            ["HOME"] = "/home/agent",
            ["Identity__Credential"] = launch.Credential,
            ["AGENT_ROLE"] = "dev",
            ["AGENT_ACTOR"] = "dev-1",
        }, ignoreOrder: true);
    }

    [Fact]
    public async Task The_child_environment_carries_the_launch_role_and_actor_over_any_parent_value()
    {
        _parentEnv["AGENT_ROLE"] = "other-role";
        _parentEnv["AGENT_ACTOR"] = "other-actor";
        var launch = await LaunchAsync(role: "reviewer", actor: "rev-7");

        using var session = Create(launch, SessionOptions() with { EnvAllowlist = ["PATH", "AGENT_ROLE", "AGENT_ACTOR"] });

        session.ChildEnvironment["AGENT_ROLE"].ShouldBe("reviewer");
        session.ChildEnvironment["AGENT_ACTOR"].ShouldBe("rev-7");
    }

    [Fact]
    public async Task The_server_environment_is_its_settings_plus_the_credential_and_no_run_key()
    {
        var launch = await LaunchAsync();

        using var session = Create(launch);

        var server = Server(session);
        server.GetProperty("command").GetString().ShouldBe("aw");
        server.GetProperty("env").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()).ShouldBe(
            new Dictionary<string, string?>
            {
                ["Workflows__default__Path"] = "/wf.yaml",
                ["Session__PublicKeyPath"] = "/keys/public.pem",
                ["Identity__Credential"] = launch.Credential,
            },
            ignoreOrder: true);
    }

    // TC-R3
    [Fact]
    public async Task The_server_args_are_unchanged_and_no_per_agent_key_file_is_written()
    {
        var launch = await LaunchAsync();
        var options = SessionOptions() with { ServerArgs = ["--stdio", "--env-file", "/keys/local.env"] };

        using var session = Create(launch, options);

        ServerArgs(session).ShouldBe(["--stdio", "--env-file", "/keys/local.env"]);
        Directory.EnumerateFiles(session.Directory).Select(Path.GetFileName).ShouldNotContain("run-public.pem");
        AllFileText().ShouldAllBe(text => !text.Contains("PublicKeyPath", StringComparison.Ordinal) || text.Contains("/keys/public.pem"));
    }

    [Theory]
    [InlineData("Session__PrivateKeyPath")]
    [InlineData("Identity__Credential")]
    [InlineData("Obsidian__ApiKey")]
    [InlineData("Store__Obsidian__ApiKey")]
    public async Task Key_material_cannot_be_allowlisted_or_configured_for_the_server(string name)
    {
        var launch = await LaunchAsync();
        var allowlisted = SessionOptions() with { EnvAllowlist = ["PATH", name] };
        var configured = SessionOptions() with { ServerEnv = new Dictionary<string, string> { [name] = "x" } };

        Factory(allowlisted).Create(launch).ShouldBeOfType<Outcome<AgentSession>.Failed>();
        Factory(configured).Create(launch).ShouldBeOfType<Outcome<AgentSession>.Failed>();
        Directory.EnumerateFileSystemEntries(_root).ShouldBeEmpty();
    }

    // After the rename the server still gets the vault settings: only credentials are refused, not the store section.
    public static TheoryData<string> DeclaredStoreEnvNames =>
        [.. AgentWorkflow.Composition.StoreModules.All.SelectMany(m => m.Settings.Select(s => AgentWorkflow.Composition.StoreModules.EnvName(m, s.Name)))];

    [Theory]
    [MemberData(nameof(DeclaredStoreEnvNames))]
    public async Task Declared_store_settings_are_accepted_for_the_server_and_the_allowlist(string name)
    {
        var launch = await LaunchAsync();
        var allowlisted = SessionOptions() with { EnvAllowlist = ["PATH", name] };
        var configured = SessionOptions() with { ServerEnv = new Dictionary<string, string> { [name] = "x" } };

        Factory(allowlisted).Create(launch).ShouldNotBeOfType<Outcome<AgentSession>.Failed>();
        Factory(configured).Create(launch).ShouldNotBeOfType<Outcome<AgentSession>.Failed>();
    }

    [Fact]
    public async Task Another_agents_token_in_the_parent_environment_never_reaches_the_child()
    {
        var launch = await LaunchAsync();

        using var session = Create(launch);

        session.ChildEnvironment["Identity__Credential"].ShouldBe(launch.Credential);
        session.ChildEnvironment.Values.ShouldNotContain(OtherAgentsToken);
        File.ReadAllText(session.McpConfigPath).ShouldNotContain(OtherAgentsToken);
    }

    [Fact]
    public async Task Concurrent_sessions_get_distinct_directories_and_credentials()
    {
        var a = await LaunchAsync("ITEM-1", actor: "dev-1");
        var b = await LaunchAsync("ITEM-2", actor: "dev-2");

        using var sessionA = Create(a);
        using var sessionB = Create(b);

        sessionA.Directory.ShouldNotBe(sessionB.Directory);
        a.Credential.ShouldNotBe(b.Credential);
        File.ReadAllText(sessionA.McpConfigPath).ShouldNotContain(b.Credential);
        File.ReadAllText(sessionB.McpConfigPath).ShouldNotContain(a.Credential);
    }

    [Fact]
    public async Task The_launch_config_denies_the_key_directories()
    {
        using var session = Create(await LaunchAsync());

        session.DenyRules.ShouldBe(["Read(//keys/**)", "Edit(//keys/**)"]);
        var deny = JsonDocument.Parse(File.ReadAllText(session.SettingsPath)).RootElement
            .GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(d => d.GetString());
        deny.ShouldBe(session.DenyRules);
    }

    [Fact]
    public async Task Discarding_the_session_leaves_no_credential_on_disk()
    {
        var launch = await LaunchAsync();
        var session = Create(launch);
        File.ReadAllText(session.McpConfigPath).ShouldContain(launch.Credential);

        session.Discard();

        Directory.Exists(session.Directory).ShouldBeFalse();
        AllFileText().ShouldNotContain(text => text.Contains(launch.Credential));
    }

    [Fact]
    public async Task A_delete_blocked_by_another_handle_is_retried_until_the_directory_is_gone()
    {
        var clock = new FakeTimeProvider(Start);
        var launch = await LaunchAsync();
        var session = ((Outcome<AgentSession>.Ok)Factory(time: clock).Create(launch)).Value;
        if (!OperatingSystem.IsWindows())
        {
            session.Discard();
            Directory.Exists(session.Directory).ShouldBeFalse();
            return;
        }

        var handle = Hold(session);
        session.Discard();

        Directory.Exists(session.Directory).ShouldBeTrue();
        File.ReadAllText(session.McpConfigPath).ShouldNotContain(launch.Credential);
        handle.Dispose();
        clock.Advance(AgentSession.RetryPeriod);
        Directory.Exists(session.Directory).ShouldBeFalse();
    }

    [Fact]
    public async Task Repeated_discard_while_locked_starts_one_retry_timer()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var clock = new CountingClock(Start);
        var session = ((Outcome<AgentSession>.Ok)Factory(time: clock).Create(await LaunchAsync())).Value;
        var handle = Hold(session);

        for (var i = 0; i < 5; i++)
        {
            session.Discard();
        }

        clock.Created.ShouldBe(1);
        handle.Dispose();
        clock.Advance(AgentSession.RetryPeriod);
        Directory.Exists(session.Directory).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_during_retry_stops_the_timer_and_makes_one_last_attempt(bool stillHeld)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var clock = new CountingClock(Start);
        var launch = await LaunchAsync();
        var session = ((Outcome<AgentSession>.Ok)Factory(time: clock).Create(launch)).Value;
        var handle = Hold(session);
        session.Discard();
        if (!stillHeld)
        {
            handle.Dispose();
        }

        session.Dispose();
        clock.Advance(AgentSession.RetryPeriod * 5);

        clock.Disposed.ShouldBe(1);
        if (stillHeld)
        {
            File.ReadAllText(session.McpConfigPath).ShouldNotContain(launch.Credential);
            handle.Dispose();
        }
        else
        {
            Directory.Exists(session.Directory).ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discard_and_dispose_are_idempotent(bool held)
    {
        var clock = new CountingClock(Start);
        var session = ((Outcome<AgentSession>.Ok)Factory(time: clock).Create(await LaunchAsync())).Value;
        var handle = held && OperatingSystem.IsWindows() ? Hold(session) : null;

        session.Discard();
        session.Dispose();
        var createdBefore = clock.Created;
        session.Dispose();
        session.Discard();
        clock.Advance(AgentSession.RetryPeriod * 3);
        handle?.Dispose();

        clock.Created.ShouldBe(createdBefore);
    }

    [Fact]
    public async Task A_directory_removed_by_someone_else_counts_as_gone()
    {
        var clock = new CountingClock(Start);
        var session = ((Outcome<AgentSession>.Ok)Factory(time: clock).Create(await LaunchAsync())).Value;
        Directory.Delete(session.Directory, true);

        session.Discard();

        clock.Created.ShouldBe(0);
    }

    [Fact]
    public void TryDeleteDirectory_reports_whether_the_directory_is_gone()
    {
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        File.WriteAllText(Path.Combine(plain, "a.txt"), "x");
        SessionFiles.TryDeleteDirectory(plain).ShouldBeTrue();
        Directory.Exists(plain).ShouldBeFalse();

        SessionFiles.TryDeleteDirectory(Path.Combine(_root, "missing")).ShouldBeTrue();

        if (OperatingSystem.IsWindows())
        {
            var locked = Path.Combine(_root, "locked");
            Directory.CreateDirectory(locked);
            var file = Path.Combine(locked, "a.txt");
            File.WriteAllText(file, "x");
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                SessionFiles.TryDeleteDirectory(locked).ShouldBeFalse();
            }

            Directory.Exists(locked).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task The_retry_fires_on_the_period_not_before()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var clock = new FakeTimeProvider(Start);
        var launch = await LaunchAsync();
        var session = ((Outcome<AgentSession>.Ok)Factory(time: clock).Create(launch)).Value;
        var handle = Hold(session);
        session.Discard();

        for (var i = 0; i < 3; i++)
        {
            clock.Advance(AgentSession.RetryPeriod);
            Directory.Exists(session.Directory).ShouldBeTrue();
            File.ReadAllText(session.McpConfigPath).ShouldNotContain(launch.Credential);
        }

        handle.Dispose();
        clock.Advance(AgentSession.RetryPeriod - TimeSpan.FromMilliseconds(1));
        Directory.Exists(session.Directory).ShouldBeTrue();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Directory.Exists(session.Directory).ShouldBeFalse();
    }

    [Fact]
    public async Task Disposing_without_a_discard_removes_the_directory()
    {
        var session = Create(await LaunchAsync());

        session.Dispose();
        session.Dispose();

        Directory.Exists(session.Directory).ShouldBeFalse();
    }

    [Fact]
    public async Task A_failed_start_leaves_nothing_behind_and_the_failure_does_not_echo_the_credential()
    {
        var launch = await LaunchAsync();
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "");

        var result = Factory(SessionOptions() with { TempRoot = blocker }).Create(launch);

        var failed = result.ShouldBeOfType<Outcome<AgentSession>.Failed>();
        failed.Violations.ShouldAllBe(v => !v.Message.Contains(launch.Credential));
        AllFileText().ShouldNotContain(text => text.Contains(launch.Credential));
    }

    [Fact]
    public async Task The_credential_never_appears_in_text_forms_of_the_session_or_launch()
    {
        var launch = await LaunchAsync();
        using var session = Create(launch);

        session.ToString().ShouldNotContain(launch.Credential);
        launch.ToString().ShouldNotContain(launch.Credential);
        session.Directory.ShouldNotContain(launch.Credential);
    }

    // TC-R4: an agent holds a leaf and no delegation key. A token it signs itself with the leaf as parent must be refused by the server.
    [Theory]
    [InlineData("reviewer", "ITEM-1")]
    [InlineData("dev", "ITEM-2")]
    [InlineData("reviewer", "ITEM-2")]
    public async Task A_token_that_names_an_agents_leaf_as_its_parent_is_rejected_by_the_server(string role, string item)
    {
        var leaf = await LaunchAsync(item: "ITEM-1", role: "dev", actor: "dev-a");
        Validator().Validate(leaf.Credential).Role.ShouldBe("dev");

        using var agentKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.CreateFromFriendlyName("nistP256"));
        var payload = TokenClaimsJwt.ToPayload(new TokenClaims("default", role, "dev-a", item));
        payload[TokenChain.Parent] = leaf.Credential;
        var forged = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Claims = payload,
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(new Microsoft.IdentityModel.Tokens.ECDsaSecurityKey(agentKey), Microsoft.IdentityModel.Tokens.SecurityAlgorithms.EcdsaSha256),
            Expires = (Start + TimeSpan.FromMinutes(5)).UtcDateTime,
            IssuedAt = Start.UtcDateTime,
            NotBefore = Start.UtcDateTime,
        });

        Should.Throw<InvalidTokenException>(() => Validator().Validate(forged));
    }

    [Fact]
    public async Task Two_agents_get_distinct_credentials_that_each_validate_as_their_own_agent()
    {
        var first = await LaunchAsync(actor: "dev-a");
        var second = await LaunchAsync(actor: "dev-b");

        Validator().Validate(first.Credential).Actor.ShouldBe("dev-a");
        Validator().Validate(second.Credential).Actor.ShouldBe("dev-b");
        first.Credential.ShouldNotBe(second.Credential);
        using var one = Create(first);
        AllFileText().ShouldAllBe(text => !text.Contains("PRIVATE KEY", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_mint_side_refuses_a_role_outside_the_grant()
    {
        var grant = RunGrants.Root(Start, roles: ["dev"]);

        TokenAttenuation.Narrow(grant, new TokenClaims("default", "reviewer", "dev-1", "ITEM-1", Start + TimeSpan.FromMinutes(5)), _clock)
            .ShouldBeOfType<Outcome<string>.Failed>();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_lifetime_past_the_grant_is_cut_to_the_grant_expiry()
    {
        var grant = RunGrants.Root(Start, life: TimeSpan.FromMinutes(10));
        using var short_ = new DelegatedRunCredentials(grant, _clock);

        var issued = await short_.IssueAsync("dev", "dev-1", "ITEM-1", TimeSpan.FromHours(1), CancellationToken.None);

        Validator().Validate(((Outcome<string>.Ok)issued).Value).Expires.ShouldBe(Start + TimeSpan.FromMinutes(10));
    }
}
