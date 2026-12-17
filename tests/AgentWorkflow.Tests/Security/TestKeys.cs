using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace AgentWorkflow.Tests.Security;

// A throwaway P-256 key pair as PEM files, the shape `setup` writes. One per test process; another pair stands in for a foreign key.
internal sealed class TestKeys
{
    public static readonly TestKeys Primary = Create("primary");

    public static readonly TestKeys Other = Create("other");

    // The environment variable that carries `Passphrase`, so hosts started in process open `EncryptedPrivateKeyPath` unattended.
    public const string PassphraseEnv = "AW_TEST_SIGNING_PASSPHRASE";

    public const string Passphrase = "test-passphrase";

    private TestKeys(string publicKeyPath, string privateKeyPath, string encryptedPrivateKeyPath)
    {
        PublicKeyPath = publicKeyPath;
        PrivateKeyPath = privateKeyPath;
        EncryptedPrivateKeyPath = encryptedPrivateKeyPath;
    }

    // The same private key as `PrivateKeyPath`, passphrase-encrypted: what hosts that sign for themselves require.
    public string EncryptedPrivateKeyPath { get; }

    // Settings that make a host open `EncryptedPrivateKeyPath` from `PassphraseEnv`.
    public static IReadOnlyDictionary<string, string?> PassphraseSettings { get; } = new Dictionary<string, string?>
    {
        ["Session:Passphrase:From"] = "env",
        ["Session:Passphrase:Env"] = PassphraseEnv,
    };

    // The same settings as host arguments.
    public static string[] PassphraseArgs { get; } = ["--Session:Passphrase:From=env", $"--Session:Passphrase:Env={PassphraseEnv}"];

    public string PublicKeyPath { get; }

    public string PrivateKeyPath { get; }

    public SigningCredentials Signing()
    {
        var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(PrivateKeyPath));
        return new SigningCredentials(new ECDsaSecurityKey(key), SecurityAlgorithms.EcdsaSha256);
    }

    private static TestKeys Create(string name)
    {
        var dir = Directory.CreateTempSubdirectory("aw-keys-").FullName;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicPath = Path.Combine(dir, $"{name}.public.pem");
        var privatePath = Path.Combine(dir, $"{name}.private.pem");
        File.WriteAllText(publicPath, key.ExportSubjectPublicKeyInfoPem());
        File.WriteAllText(privatePath, key.ExportPkcs8PrivateKeyPem());
        var encryptedPath = Path.Combine(dir, $"{name}.encrypted.private.pem");
        File.WriteAllText(encryptedPath, key.ExportEncryptedPkcs8PrivateKeyPem(Passphrase, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000)));
        Environment.SetEnvironmentVariable(PassphraseEnv, Passphrase);
        return new TestKeys(publicPath, privatePath, encryptedPath);
    }
}
