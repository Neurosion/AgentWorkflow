using AgentWorkflow.Application.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using AgentWorkflow.Application;

namespace AgentWorkflow.Composition;

// Where a call's identity comes from, for every interface. Throws InvalidTokenException; ToolCalls answers it.
public interface IIdentitySource
{
    // Argument mode only: every tool lists the token argument.
    bool DeclaresToken { get; }

    RequestContext Resolve(string? token);
}

// Each call carries its own token in the visible "token" argument: no known MCP client lets the calling agent attach custom _meta
// per call, so a token parked there could never be sent. The token is still signature-verified and unforgeable; only its carriage is plaintext.
public sealed class ArgumentIdentity(ITokenValidator validator) : IIdentitySource
{
    public bool DeclaresToken => true;

    public RequestContext Resolve(string? token) => IdentityClaims.ToContext(validator.Validate(token));
}

// One identity per process, read from IdentityOptions (the credential was decoded into it once, at startup); a call's token argument is ignored.
// The credential's expiry is the lease: past it every call is refused, so the process must be restarted with a fresh one.
public sealed class ConnectionIdentity : IIdentitySource
{
    private readonly TimeProvider _time;
    private readonly IdentityOptions _options;
    private readonly RequestContext _context;

    public ConnectionIdentity(IOptions<IdentityOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        _time = time;
        _options = options.Value;
        _context = new RequestContext(
            _options.Workflow ?? throw new InvalidOperationException(_options.Problem ?? $"{IdentityOptions.Section}:{nameof(IdentityOptions.Workflow)} is unset; the credential was not decoded."),
            _options.Role,
            _options.Actor,
            _options.Item);
    }

    public bool DeclaresToken => false;

    public RequestContext Resolve(string? token)
    {
        if (IdentityClaims.Expired(_options, _time))
        {
            throw new InvalidTokenException(
                InvalidTokenReason.Expired,
                $"Credential expired; lease over at {_options.Expires:yyyy-MM-dd'T'HH:mm:ss'Z'}. Ask your orchestrator to restart this server with a fresh credential.");
        }

        return _context;
    }
}

public static class IdentitySourceExtensions
{
    // Needs AddIdentityOptions and AddTokenValidation; one IIdentitySource per process, chosen by Identity:Mode.
    public static IServiceCollection AddIdentitySource(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IIdentitySource>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<IdentityOptions>>();
            return options.Value.Resolved == IdentityMode.Connection
                ? new ConnectionIdentity(options, sp.GetRequiredService<TimeProvider>())
                : new ArgumentIdentity(sp.GetRequiredService<ITokenValidator>());
        });
        return services;
    }

    // Needs AddTokenValidation; the identity options and the source together.
    public static IServiceCollection AddIdentitySource(this IServiceCollection services, IConfiguration config) =>
        services.AddIdentityOptions(config).AddIdentitySource();
}
