using System.Text.Json;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Mcp;
using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Tests.Security;
using AgentWorkflow.Tests.Mcp.Reading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using Shouldly;
using AgentWorkflow.Application;
using AgentWorkflow.Composition;

namespace AgentWorkflow.Tests.Mcp.Composition;

// Identity comes from the connection's credential (connection mode) or from each call's token argument (argument mode).
public sealed class IdentitySourceTests
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private static readonly Dictionary<string, string?> Es256 = new()
    {
        ["Session:PublicKeyPath"] = TestKeys.Primary.PublicKeyPath,
    };

    private string Credential(TestKeys? keys = null, TimeSpan? lifetime = null, string role = "dev", string? item = "PROJ-7") =>
        SignedTokenMinter.Ecdsa(
            Options.Create(new TokenOptions { PrivateKeyPath = (keys ?? TestKeys.Primary).PrivateKeyPath, Lifetime = lifetime ?? TimeSpan.FromHours(1) }),
            _clock).Mint(new TokenClaims("default", role, "dev-1", item));

    private ServiceProvider Services(Dictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddTokenValidation(config.GetSection(WorkflowComposition.SessionSection));
        services.AddIdentitySource(config);
        return services.BuildServiceProvider();
    }

    private Dictionary<string, string?> With(Dictionary<string, string?> baseSettings, params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>(baseSettings);
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return settings;
    }

    private static string StartupFailure(ServiceProvider sp) =>
        Should.Throw<OptionsValidationException>(() => sp.GetRequiredService<IOptions<IdentityOptions>>().Value).Message;

    private static string? Call(string? token = null) => token;

    [Fact]
    public void Auto_with_a_credential_is_connection_identity()
    {
        using var sp = Services(With(Es256, ("Identity:Credential", Credential())));

        var source = sp.GetRequiredService<IIdentitySource>();

        source.ShouldBeOfType<ConnectionIdentity>();
        source.DeclaresToken.ShouldBeFalse();
    }

    [Fact]
    public void Auto_without_a_credential_is_argument_identity()
    {
        using var sp = Services(Es256);

        var source = sp.GetRequiredService<IIdentitySource>();

        source.ShouldBeOfType<ArgumentIdentity>();
        source.DeclaresToken.ShouldBeTrue();
    }

    [Fact]
    public void Argument_mode_ignores_a_credential() =>
        Services(With(Es256, ("Identity:Mode", "argument"), ("Identity:Credential", Credential())))
            .GetRequiredService<IIdentitySource>().ShouldBeOfType<ArgumentIdentity>();

    [Fact]
    public void Connection_mode_without_a_credential_fails_startup() =>
        StartupFailure(Services(With(Es256, ("Identity:Mode", "connection")))).ShouldContain("Identity:Credential");

    [Fact]
    public void A_credential_from_another_key_fails_startup_without_echoing_it()
    {
        var credential = Credential(TestKeys.Other);

        var message = StartupFailure(Services(With(Es256, ("Identity:Credential", credential))));

        message.ShouldContain("Identity:Credential");
        message.ShouldContain("not recognised");
        message.ShouldNotContain(credential);
    }

    [Fact]
    public void Argument_mode_still_refuses_a_setting_that_conflicts_with_the_credential() =>
        StartupFailure(Services(With(Es256, ("Identity:Mode", "argument"), ("Identity:Credential", Credential()), ("Identity:Role", "human"))))
            .ShouldContain("Identity:Role is 'human' but the credential already fixes role 'dev'; it cannot be overridden");

    [Fact]
    public void Argument_mode_still_refuses_an_expired_credential()
    {
        var credential = Credential(lifetime: TimeSpan.FromMinutes(1));
        _clock.Advance(TimeSpan.FromHours(1));

        StartupFailure(Services(With(Es256, ("Identity:Mode", "argument"), ("Identity:Credential", credential)))).ShouldContain("expired");
    }

    [Fact]
    public void An_expired_credential_fails_startup()
    {
        var credential = Credential(lifetime: TimeSpan.FromMinutes(1));
        _clock.Advance(TimeSpan.FromHours(1));

        StartupFailure(Services(With(Es256, ("Identity:Credential", credential)))).ShouldContain("expired");
    }

    [Fact]
    public void Connection_identity_resolves_the_credentials_claims_and_ignores_a_stray_token()
    {
        using var sp = Services(With(Es256, ("Identity:Credential", Credential())));
        var source = sp.GetRequiredService<IIdentitySource>();

        source.Resolve(Call()).ShouldBe(new RequestContext("default", "dev", "dev-1", "PROJ-7"));
        source.Resolve(Call(TestTokens.Mint("default", "pm", "pm-1"))).Role.ShouldBe("dev");
    }

    [Fact]
    public void Connection_identity_refuses_calls_once_the_credential_expires()
    {
        using var sp = Services(With(Es256, ("Identity:Credential", Credential(lifetime: TimeSpan.FromHours(1)))));
        var source = sp.GetRequiredService<IIdentitySource>();
        source.Resolve(Call()).Role.ShouldBe("dev");

        _clock.Advance(TimeSpan.FromHours(1));

        var failure = Should.Throw<InvalidTokenException>(() => source.Resolve(Call()));
        failure.Reason.ShouldBe(InvalidTokenReason.Expired);
        failure.Message.ShouldContain("Credential expired; lease over");
    }

    [Fact]
    public void Argument_identity_reads_each_calls_token()
    {
        using var sp = Services(Es256);
        var source = sp.GetRequiredService<IIdentitySource>();

        source.Resolve(Call(TestTokens.Mint("default", "pm", "pm-1"))).ShouldBe(new RequestContext("default", "pm", "pm-1"));
        Should.Throw<InvalidTokenException>(() => source.Resolve(Call())).Reason.ShouldBe(InvalidTokenReason.Missing);
    }
}
