using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Security;

public sealed class TokenOptionsValidator : IValidateOptions<TokenOptions>
{
    // HMAC-SHA256 needs enough entropy that a brute force isn't practical.
    private const int MinSecretLength = 32;

    public ValidateOptionsResult Validate(string? name, TokenOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.TokenSecret.Length < MinSecretLength)
        {
            return ValidateOptionsResult.Fail($"TokenSecret must be at least {MinSecretLength} characters.");
        }

        return options.Lifetime > TimeSpan.Zero
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Lifetime must be positive.");
    }
}
