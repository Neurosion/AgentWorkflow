using System.Security.Cryptography;
using AgentWorkflow.Core.Contracts;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace AgentWorkflow.Application.Security;

internal static class EcdsaKeys
{
    public const string PublicSetting = nameof(TokenOptions.PublicKeyPath);
    public const string PrivateSetting = nameof(TokenOptions.PrivateKeyPath);

    public static ECDsaSecurityKey Public(IOptions<TokenOptions> options) =>
        new(PemKeys.Load(PublicSetting, Value(options).PublicKeyPath, PemKeys.PublicLabels));

    public static ECDsaSecurityKey Private(IOptions<TokenOptions> options) =>
        new(PemKeys.Load(PrivateSetting, Value(options).PrivateKeyPath, PemKeys.PrivateLabels));

    // The private key when it is passphrase-encrypted; a violation when the passphrase is refused or the key is plaintext.
    public static Outcome<ECDsa> PrivateEncrypted(IOptions<TokenOptions> options, IPassphraseSource passphrase) =>
        PemKeys.LoadEncrypted(PrivateSetting, Value(options).PrivateKeyPath, PemKeys.PrivateLabels, passphrase);

    private static TokenOptions Value(IOptions<TokenOptions> options) => (options ?? throw new ArgumentNullException(nameof(options))).Value;
}
