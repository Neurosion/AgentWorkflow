using Microsoft.Extensions.Options;

namespace AgentWorkflow.Application.Security;

// What a server needs to verify: a readable public key. The private key is the minter's (MinterOptionsValidator).
public sealed class TokenOptionsValidator : IValidateOptions<TokenOptions>
{
    public ValidateOptionsResult Validate(string? name, TokenOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problem = PemKeys.Problem(EcdsaKeys.PublicSetting, options.PublicKeyPath, PemKeys.PublicLabels)
            ?? LifetimeProblem(options);
        return problem is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problem);
    }

    internal static string? LifetimeProblem(TokenOptions options) => options.Lifetime > TimeSpan.Zero ? null : "Lifetime must be positive.";
}

// What a minter needs: a readable private key. A minter does not need the public key; when one is
// configured the private key must be its pair, else every token minted would be refused by the server.
public sealed class MinterOptionsValidator : IValidateOptions<TokenOptions>
{
    public ValidateOptionsResult Validate(string? name, TokenOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problem = KeyProblem(options)
            ?? TokenOptionsValidator.LifetimeProblem(options);
        return problem is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problem);
    }

    private static string? KeyProblem(TokenOptions options)
    {
        // An encrypted key opens only with the passphrase, which options validation does not have: it is accepted as present, and its
        // content and pairing are checked when the key is loaded.
        if (!string.IsNullOrWhiteSpace(options.PrivateKeyPath) && PemKeys.IsEncrypted(options.PrivateKeyPath) is { IsOk: true, Value: true })
        {
            return string.IsNullOrWhiteSpace(options.PublicKeyPath) ? null : PemKeys.Problem(EcdsaKeys.PublicSetting, options.PublicKeyPath, PemKeys.PublicLabels);
        }

        var problem = PemKeys.Problem(EcdsaKeys.PrivateSetting, options.PrivateKeyPath, PemKeys.PrivateLabels);
        if (problem is not null || string.IsNullOrWhiteSpace(options.PublicKeyPath))
        {
            return problem;
        }

        return PemKeys.Problem(EcdsaKeys.PublicSetting, options.PublicKeyPath, PemKeys.PublicLabels)
            ?? (PemKeys.PairMatches(options.PrivateKeyPath, options.PublicKeyPath)
                ? null
                : $"{EcdsaKeys.PrivateSetting} '{options.PrivateKeyPath}' is not the pair of {EcdsaKeys.PublicSetting} '{options.PublicKeyPath}'.");
    }
}
