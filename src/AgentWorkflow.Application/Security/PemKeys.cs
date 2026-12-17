using System.Formats.Asn1;
using System.Security.Cryptography;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Security;

// ES256 key files. Messages name the setting and path only, never file content.
internal static class PemKeys
{
    private const int P256Bits = 256;
    private const string NistP256Oid = "1.2.840.10045.3.1.7";

    internal static readonly string[] PublicLabels = ["PUBLIC KEY"];

    internal static readonly string[] PrivateLabels = ["PRIVATE KEY", "EC PRIVATE KEY"];

    internal const string EncryptedLabel = "ENCRYPTED PRIVATE KEY";

    // PBKDF2-SHA256 work factor for the passphrase (OWASP's figure for PBKDF2-HMAC-SHA256).
    internal const int PassphraseIterations = 600_000;

    internal const string EncryptFix = "run 'aw setup --encrypt-key'";

    internal static PbeParameters PassphraseParameters => new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, PassphraseIterations);

    // Some platforms leave Oid.Value empty and give only a friendly name. A curve that names itself by neither is judged by key size alone.
    internal static bool IsNistP256(ECCurve curve)
    {
        var oid = curve.Oid?.Value;
        var name = curve.Oid?.FriendlyName;
        return (string.IsNullOrEmpty(oid) && string.IsNullOrEmpty(name)) || oid == NistP256Oid || name is "nistP256" or "ECDSA_P256";
    }

    // The namedCurve OID in a plaintext key's DER (SubjectPublicKeyInfo, PKCS#8 or SEC1 ECPrivateKey), or null when it cannot be read.
    internal static string? CurveOid(string pemText, PemFields fields, string label)
    {
        try
        {
            var der = Convert.FromBase64String(pemText[fields.Base64Data].ToString());
            var reader = new AsnReader(der, AsnEncodingRules.DER).ReadSequence();
            if (label == "EC PRIVATE KEY")
            {
                reader.ReadInteger();
                reader.ReadOctetString();
                var parameters = reader.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true));
                return parameters.ReadObjectIdentifier();
            }

            if (label == "PRIVATE KEY")
            {
                reader.ReadInteger();
            }

            var algorithm = reader.ReadSequence();
            algorithm.ReadObjectIdentifier();
            return algorithm.ReadObjectIdentifier();
        }
        catch (Exception e) when (e is AsnContentException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    // True when the private key file is the pair of the public key file. Both must already load (see Problem).
    public static bool PairMatches(string privatePath, string publicPath)
    {
        using var privateKey = Load(EcdsaKeys.PrivateSetting, privatePath, PrivateLabels);
        using var publicKey = Load(EcdsaKeys.PublicSetting, publicPath, PublicLabels);
        return privateKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(publicKey.ExportSubjectPublicKeyInfo());
    }

    // Null when the file holds a P-256 key under one of the labels.
    public static string? Problem(string setting, string path, IReadOnlyList<string> labels)
    {
        using var loaded = TryLoad(setting, path, labels, out var problem);
        return problem;
    }

    public static ECDsa Load(string setting, string path, IReadOnlyList<string> labels) =>
        TryLoad(setting, path, labels, out var problem) ?? throw new InvalidOperationException(problem);

    private static ECDsa? TryLoad(string setting, string path, IReadOnlyList<string> labels, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            problem = $"{setting} is required.";
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            problem = $"{setting} '{path}' could not be read ({e.GetType().Name}).";
            return null;
        }

        var label = PemEncoding.TryFind(text, out var fields) ? text[fields.Label] : null;
        if (label is null || !labels.Contains(label))
        {
            problem = $"{setting} '{path}' must hold a PEM {labels[0]} (-----BEGIN {labels[0]}-----).";
            return null;
        }

        var curve = CurveOid(text, fields, label);
        if (curve is not null && curve != NistP256Oid)
        {
            problem = $"{setting} '{path}' must hold a P-256 key for es256.";
            return null;
        }

        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(text[fields.Location]);
            // KeySize alone also admits other 256-bit curves (brainpoolP256r1, secp256k1).
            if (key.KeySize == P256Bits && IsNistP256(key.ExportParameters(false).Curve))
            {
                return key;
            }

            problem = $"{setting} '{path}' must hold a P-256 key for es256.";
        }
        catch (PlatformNotSupportedException)
        {
            // The curve is P-256 (or unreadable): the OS crypto library failed on this key for its own reasons.
            problem = $"{setting} '{path}' could not be loaded by this platform's crypto library.";
        }
        catch (CryptographicException)
        {
            problem = $"{setting} '{path}' is not a valid EC key.";
        }

        key.Dispose();
        return null;
    }

    // True for an encrypted PKCS#8 key, false for a plaintext one; a missing, unreadable or non-key file is a violation, never an exception.
    public static Outcome<bool> IsEncrypted(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Outcome<bool>.Fail("key-unreadable", $"Private key '{path}' could not be read ({e.GetType().Name}).");
        }

        var label = PemEncoding.TryFind(text, out var fields) ? text[fields.Label] : null;
        if (label == EncryptedLabel) return Outcome.Ok(true);
        if (label is not null && PrivateLabels.Contains(label)) return Outcome.Ok(false);
        return Outcome<bool>.Fail("key-invalid", $"Private key '{path}' does not hold a PEM private key.");
    }

    // Loads a passphrase-encrypted private key. A plaintext key is refused with the fix; a wrong passphrase is refused without echoing
    // the passphrase or any key bytes. The passphrase array is zeroed on every path.
    public static Outcome<ECDsa> LoadEncrypted(string setting, string path, IReadOnlyList<string> labels, IPassphraseSource passphrase)
    {
        var encrypted = IsEncrypted(path);
        if (!encrypted.IsOk) return Outcome<ECDsa>.Fail(encrypted.Violation!);
        if (!encrypted.Value)
            return Outcome<ECDsa>.Fail("key-plaintext", $"{setting} '{path}' holds a plaintext private key; {EncryptFix} to encrypt it.");

        var read = passphrase.Read($"Signing key passphrase for {Path.GetFileName(path)}: ");
        if (!read.IsOk) return Outcome<ECDsa>.Fail(read.Violation!);
        var chars = read.Value!;
        try
        {
            if (chars.Length == 0) return Outcome<ECDsa>.Fail("passphrase-empty", $"The passphrase for {setting} '{path}' is empty.");
            var key = ECDsa.Create();
            try
            {
                key.ImportFromEncryptedPem(File.ReadAllText(path), chars);
                if (key.KeySize == P256Bits && IsNistP256(key.ExportParameters(false).Curve)) return Outcome.Ok(key);
                key.Dispose();
                return Outcome<ECDsa>.Fail("key-invalid", $"{setting} '{path}' must hold a P-256 key for es256.");
            }
            catch (PlatformNotSupportedException)
            {
                key.Dispose();
                return Outcome<ECDsa>.Fail("key-invalid", $"{setting} '{path}' could not be loaded on this platform; the key must be P-256");
            }
            catch (CryptographicException)
            {
                key.Dispose();
                return Outcome<ECDsa>.Fail("passphrase-wrong", $"{setting} '{path}' could not be decrypted: wrong passphrase or damaged key file.");
            }
        }
        finally
        {
            Array.Clear(chars);
        }
    }
}
