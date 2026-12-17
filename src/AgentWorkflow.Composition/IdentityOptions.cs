using AgentWorkflow.Application.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using AgentWorkflow.Application;

namespace AgentWorkflow.Composition;

// The identity half every host shares: options, their startup validator and the claims-to-context mapping.
// Names no MCP SDK type; reading identity off an MCP call is IIdentitySource's job.
public enum IdentityMode
{
    // Connection when Identity:Credential is set, else argument.
    Auto,
    Connection,
    Argument,
}

public sealed class IdentityOptions
{
    public const string Section = "Identity";

    public IdentityMode Mode { get; set; } = IdentityMode.Auto;

    // A token minted for this server process; the launcher passes it, the agent never sees it.
    public string? Credential { get; set; }

    // The CLI's identity claims, merged with the credential's. Each must equal the claim the credential already fixes,
    // or fills one it leaves open; with no credential the CLI signs a token from them with the operator's key.
    public string? Workflow { get; set; }

    public string? Role { get; set; }

    public string? Actor { get; set; }

    public string? Item { get; set; }

    // The credential's expiry. Filled from the credential; the lease is over at this instant.
    public DateTimeOffset? Expires { get; set; }

    // Why the credential cannot be used (invalid, expired, or a setting that contradicts it); startup reports it.
    internal string? Problem { get; set; }

    // The claim a setting contradicts, as an error text; null when every set claim equals the one the token carries.
    public string? ConflictWith(TokenClaims claims)
    {
        var carried = new (string Name, string? Setting, string? Claim, string Label)[]
        {
            (nameof(Workflow), Workflow, claims.WorkflowId, "workflow"),
            (nameof(Role), Role, claims.Role, "role"),
            (nameof(Actor), Actor, claims.Actor, "actor"),
            (nameof(Item), Item, claims.Item, "item"),
        };
        foreach (var (name, setting, claim, label) in carried)
        {
            if (!string.IsNullOrWhiteSpace(setting) && !string.IsNullOrWhiteSpace(claim) && setting != claim)
            {
                return $"{Section}:{name} is '{setting}' but the credential already fixes {label} '{claim}'; it cannot be overridden";
            }
        }

        return null;
    }

    // True when any claim setting is present.
    public bool HasClaims => !string.IsNullOrWhiteSpace(Workflow) || !string.IsNullOrWhiteSpace(Role)
        || !string.IsNullOrWhiteSpace(Actor) || !string.IsNullOrWhiteSpace(Item);

    public IdentityMode Resolved => Mode != IdentityMode.Auto
        ? Mode
        : string.IsNullOrWhiteSpace(Credential) ? IdentityMode.Argument : IdentityMode.Connection;
}

internal static class IdentityClaims
{
    public static RequestContext ToContext(TokenClaims claims) => new(claims.WorkflowId, claims.Role, claims.Actor, claims.Item);

    public static bool Expired(IdentityOptions options, TimeProvider time) => options.Expires is { } expires && time.GetUtcNow() >= expires;
}

// Signs the claims in IdentityOptions into a credential with the operator's key. Only the CLI registers one; a server never holds a key.
public interface IIdentitySigner
{
    string Sign(IdentityOptions options);
}

// The one place a credential is decoded: its claims are copied into the options, so everything downstream reads IdentityOptions only.
// With no credential and a signer, the settings are signed first and the result goes through the same decode.
internal sealed class IdentityOptionsAdopter(IServiceProvider services) : IPostConfigureOptions<IdentityOptions>
{
    public void PostConfigure(string? name, IdentityOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Credential))
        {
            if (!options.HasClaims || services.GetService<IIdentitySigner>() is not { } signer)
            {
                return;
            }

            try
            {
                options.Credential = signer.Sign(options);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                options.Problem = $"no {IdentityOptions.Section}:{nameof(IdentityOptions.Credential)} and no signing key: {e.Message}";
                return;
            }
        }

        try
        {
            _ = services.GetRequiredService<IOptions<TokenOptions>>().Value;
        }
        catch (OptionsValidationException e)
        {
            options.Problem = $"{IdentityOptions.Section}:{nameof(IdentityOptions.Credential)} cannot be checked: {e.Message}";
            return;
        }

        var validator = services.GetRequiredService<ITokenValidator>();
        TokenClaims? claims = null;
        string? problem;
        try
        {
            problem = TokenRefusal.Of(() =>
            {
                claims = validator.Validate(options.Credential);
                return null;
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A key that cannot be loaded or used is a setting problem, not a crash. Only the type is named: the message could carry key or credential material.
            problem = $"the signing key could not be used ({e.GetType().Name})";
        }

        if (claims is null)
        {
            options.Problem = $"{IdentityOptions.Section}:{nameof(IdentityOptions.Credential)} is not valid: {problem?.TrimEnd().TrimEnd('.')}. Mint a fresh credential and restart.";
            return;
        }

        if (options.ConflictWith(claims) is { } conflict)
        {
            options.Problem = conflict;
            return;
        }

        options.Workflow = Blank(options.Workflow) ?? claims.WorkflowId;
        options.Role = Blank(options.Role) ?? claims.Role;
        options.Actor = Blank(options.Actor) ?? claims.Actor;
        options.Item = Blank(options.Item) ?? claims.Item;
        options.Expires = claims.Expires;
        if (IdentityClaims.Expired(options, services.GetRequiredService<TimeProvider>()))
        {
            options.Problem = $"{IdentityOptions.Section}:{nameof(IdentityOptions.Credential)} is not valid: Credential expired at {options.Expires:yyyy-MM-dd'T'HH:mm:ss'Z'}. Mint a fresh credential and restart.";
        }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

// Startup refuses a connection identity it could not honour; the credential is never echoed.
internal sealed class IdentityOptionsValidator : IValidateOptions<IdentityOptions>
{
    private const string Credential = $"{IdentityOptions.Section}:{nameof(IdentityOptions.Credential)}";

    public ValidateOptionsResult Validate(string? name, IdentityOptions options)
    {
        // Whatever the mode, a credential (given or signed) that could not be adopted is refused.
        if (options.Problem is { } early)
        {
            return ValidateOptionsResult.Fail(early);
        }

        if (options.Resolved != IdentityMode.Connection)
        {
            return ValidateOptionsResult.Skip;
        }

        if (string.IsNullOrWhiteSpace(options.Credential))
        {
            return ValidateOptionsResult.Fail($"{Credential} is required when {IdentityOptions.Section}:{nameof(IdentityOptions.Mode)} is connection.");
        }

        return ValidateOptionsResult.Success;
    }
}

public static class IdentityOptionsExtensions
{
    public static IServiceCollection AddIdentityOptions(this IServiceCollection services, IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        services.AddOptions<IdentityOptions>().Bind(config.GetSection(IdentityOptions.Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<IdentityOptions>, IdentityOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<IdentityOptions>, IdentityOptionsAdopter>());
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }
}
