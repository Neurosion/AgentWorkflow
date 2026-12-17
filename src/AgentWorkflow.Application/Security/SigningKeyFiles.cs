using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application.Security;

// The ES256 key pair `setup` writes. A new private key file is created owner-only (ACL on Windows, 0600 elsewhere) and never widened after.
public static class SigningKeyFiles
{
    // Created: a new pair was generated. SharedWarning: an existing private key that others can read (never set for a new one).
    public sealed record Result(bool Created, string? SharedWarning);

    // An existing private key is kept (re-runs must not invalidate minted tokens); its public half is rewritten from it.
    public static Result Ensure(string privateKeyPath, string publicKeyPath) => Ensure(privateKeyPath, publicKeyPath, OpenOwnerOnly);

    // The open step is a seam so tests can make the write fail after the file exists.
    internal static Result Ensure(string privateKeyPath, string publicKeyPath, Func<string, Stream> open)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPath);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(privateKeyPath))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(publicKeyPath))!);

        var created = !File.Exists(privateKeyPath);
        using var key = created
            ? ECDsa.Create(ECCurve.NamedCurves.nistP256)
            : PemKeys.Load(EcdsaKeys.PrivateSetting, privateKeyPath, PemKeys.PrivateLabels);
        if (created)
        {
            WriteOwnerOnly(privateKeyPath, key.ExportPkcs8PrivateKeyPem(), open);
        }

        File.WriteAllText(publicKeyPath, key.ExportSubjectPublicKeyInfoPem());
        var warning = !created && IsKnownShared(privateKeyPath)
            ? $"Private key {privateKeyPath} is readable by other accounts. Restrict it to your account."
            : null;
        return new Result(created, warning);
    }

    // The passphrase-encrypted form of Ensure: a new private key is written as encrypted PKCS#8 (never plaintext); an existing encrypted key is
    // opened with the passphrase so its public half can be rewritten, and an existing plaintext key is refused with the fix.
    // Failures throw InvalidOperationException like PemKeys.Load; messages never hold the passphrase.
    public static Result Ensure(string privateKeyPath, string publicKeyPath, IPassphraseSource passphrase) =>
        Ensure(privateKeyPath, publicKeyPath, passphrase, OpenOwnerOnly);

    internal static Result Ensure(string privateKeyPath, string publicKeyPath, IPassphraseSource passphrase, Func<string, Stream> open)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPath);
        ArgumentNullException.ThrowIfNull(passphrase);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(privateKeyPath))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(publicKeyPath))!);

        var created = !File.Exists(privateKeyPath);
        ECDsa key;
        if (created)
        {
            key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var pem = EncryptedPem(key, passphrase, privateKeyPath);
            if (!pem.IsOk) { key.Dispose(); throw new InvalidOperationException(pem.Violation!.Message); }
            WriteOwnerOnly(privateKeyPath, pem.Value!, open);
        }
        else
        {
            var loaded = PemKeys.LoadEncrypted(EcdsaKeys.PrivateSetting, privateKeyPath, PemKeys.PrivateLabels, passphrase);
            if (!loaded.IsOk) throw new InvalidOperationException(loaded.Violation!.Message);
            key = loaded.Value!;
        }

        using (key)
        {
            File.WriteAllText(publicKeyPath, key.ExportSubjectPublicKeyInfoPem());
        }

        var warning = !created && IsKnownShared(privateKeyPath)
            ? $"Private key {privateKeyPath} is readable by other accounts. Restrict it to your account."
            : null;
        return new Result(created, warning);
    }

    // Encrypts an existing plaintext private key in place (`aw setup --encrypt-key`). True when it was migrated, false when it was already
    // encrypted. The encrypted copy is written owner-only beside the key and moved over it, so a failure leaves the original and no temp file.
    public static Outcome<bool> Encrypt(string privateKeyPath, IPassphraseSource passphrase) => Encrypt(privateKeyPath, passphrase, OpenOwnerOnly);

    internal static Outcome<bool> Encrypt(string privateKeyPath, IPassphraseSource passphrase, Func<string, Stream> open)
    {
        var encrypted = PemKeys.IsEncrypted(privateKeyPath);
        if (!encrypted.IsOk) return Outcome<bool>.Fail(encrypted.Violation!);
        if (encrypted.Value) return Outcome.Ok(false);

        using var key = PemKeys.Load(EcdsaKeys.PrivateSetting, privateKeyPath, PemKeys.PrivateLabels);
        var pem = EncryptedPem(key, passphrase, privateKeyPath);
        if (!pem.IsOk) return Outcome<bool>.Fail(pem.Violation!);

        var temp = privateKeyPath + ".encrypting.tmp";
        try
        {
            File.Delete(temp);
            WriteOwnerOnly(temp, pem.Value!, open);
            File.Move(temp, privateKeyPath, overwrite: true);
            return Outcome.Ok(true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            File.Delete(temp);
            return Outcome<bool>.Fail("key-encrypt-failed", $"Private key '{privateKeyPath}' was left as it was: {e.GetType().Name} while writing the encrypted copy.");
        }
    }

    private static Outcome<string> EncryptedPem(ECDsa key, IPassphraseSource passphrase, string path)
    {
        var read = passphrase.Read($"New signing key passphrase for {Path.GetFileName(path)}: ");
        if (!read.IsOk) return Outcome<string>.Fail(read.Violation!);
        var chars = read.Value!;
        try
        {
            return chars.Length == 0
                ? Outcome<string>.Fail("passphrase-empty", "The signing key passphrase is empty.")
                : Outcome.Ok(key.ExportEncryptedPkcs8PrivateKeyPem(chars, PemKeys.PassphraseParameters));
        }
        finally
        {
            Array.Clear(chars);
        }
    }

    // A half-written key must not survive: the next run would load it as the real one.
    private static void WriteOwnerOnly(string path, string pem, Func<string, Stream> open)
    {
        var stream = open(path);
        try
        {
            using (stream)
            {
                stream.Write(Encoding.ASCII.GetBytes(pem));
            }
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    // True only when the file is known to be owner-only. A check that cannot decide (FAT, a network share, a missing file) is false, so a gate
    // that guards a secret refuses rather than passes. Windows: only the current user, SYSTEM and Administrators may be granted access.
    // Elsewhere: no group or other bits.
    internal static bool IsOwnerOnly(string path) => Check(path) == true;

    // True only when the file is known to be readable by others; what cannot be checked is not reported as exposed (no false warning).
    internal static bool IsKnownShared(string path) => Check(path) == false;

    private static bool? Check(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return OnlyOwnerCanAccess(path);
            }

            const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & others) == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or System.Security.SecurityException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool OnlyOwnerCanAccess(string path)
    {
        var allowed = new[]
        {
            WindowsIdentity.GetCurrent().User,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        };
        return new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow)
            .All(r => allowed.Contains(r.IdentityReference));
    }

    // Permissions are set at creation, so the key is never readable by others even briefly.
    internal static Stream OpenOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No current Windows user to own the private key.");
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security);
        }

        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }
}
