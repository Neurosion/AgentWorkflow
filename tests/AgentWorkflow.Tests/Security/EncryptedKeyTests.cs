using System.Formats.Asn1;
using System.Security.Cryptography;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Core.Contracts;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

// The signing key is stored passphrase-encrypted (PKCS#8, PBES2 AES-256-CBC + PBKDF2-SHA256) and opens only with the person's passphrase.
public sealed class EncryptedKeyTests : IDisposable
{
    private const string Pass = "correct horse battery staple";

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-enc-").FullName;

    private string Private => Path.Combine(_dir, "k.private.pem");

    private string Public => Path.Combine(_dir, "k.public.pem");

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_dir, recursive: true);
    }

    // Hands out a copy so the test can still see that the library zeroed the array it was given.
    private sealed class Source(string? text, string? failure = null) : IPassphraseSource
    {
        public List<char[]> Given { get; } = [];

        public int Calls { get; private set; }

        public Outcome<char[]> Read(string prompt)
        {
            Calls++;
            if (failure is not null) return Outcome<char[]>.Fail("no-passphrase", failure);
            var chars = (text ?? "").ToCharArray();
            Given.Add(chars);
            return Outcome.Ok(chars);
        }
    }

    private SigningKeyFiles.Result Create() => SigningKeyFiles.Ensure(Private, Public, new Source(Pass));

    private static Outcome<ECDsa> Load(string path, IPassphraseSource source) =>
        PemKeys.LoadEncrypted("PrivateKeyPath", path, PemKeys.PrivateLabels, source);

    private void Plaintext()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        File.WriteAllText(Private, key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(Public, key.ExportSubjectPublicKeyInfoPem());
    }

    [Fact]
    public void TC_K1_an_encrypted_key_without_a_passphrase_is_refused_and_yields_no_key()
    {
        Create();

        var none = Load(Private, new Source(null, "no console"));
        var empty = Load(Private, new Source(""));

        none.IsOk.ShouldBeFalse();
        none.Violation!.Message.ShouldBe("no console");
        empty.IsOk.ShouldBeFalse();
        empty.Violation!.Code.ShouldBe("passphrase-empty");
    }

    [Fact]
    public void TC_K2_a_wrong_passphrase_is_refused_and_the_message_holds_neither_passphrase_nor_key_bytes()
    {
        Create();
        var pem = File.ReadAllText(Private);

        var r = Load(Private, new Source("zq9-hunter2"));

        r.IsOk.ShouldBeFalse();
        r.Violation!.Code.ShouldBe("passphrase-wrong");
        r.Violation.Message.ShouldNotContain("zq9-hunter2");
        var body = pem.Split('\n').Where(l => !l.StartsWith("-----", StringComparison.Ordinal)).Aggregate("", (a, l) => a + l.Trim());
        r.Violation.Message.ShouldNotContain(body[..20]);
    }

    [Fact]
    public void TC_K3_the_right_passphrase_loads_and_the_pair_matches()
    {
        Create();

        var r = Load(Private, new Source(Pass));

        r.IsOk.ShouldBeTrue(r.Violation?.Message);
        using var key = r.Value!;
        using var pub = ECDsa.Create();
        pub.ImportFromPem(File.ReadAllText(Public));
        key.ExportSubjectPublicKeyInfo().ShouldBe(pub.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public void TC_K4_the_file_is_encrypted_pkcs8_with_pbes2_aes256_and_sha256()
    {
        Create();
        var text = File.ReadAllText(Private);

        text.ShouldStartWith("-----BEGIN ENCRYPTED PRIVATE KEY-----");
        text.ShouldNotContain("BEGIN EC PRIVATE KEY");
        text.ShouldNotContain("BEGIN PRIVATE KEY");
        var der = PemEncoding.TryFind(text, out var fields) ? Convert.FromBase64String(text[fields.Base64Data]) : throw new InvalidOperationException("no PEM");
        var info = Pkcs8Info(der);
        info.Algorithm.ShouldBe(PbeEncryptionAlgorithm.Aes256Cbc);
        info.Hash.ShouldBe(HashAlgorithmName.SHA256);
        info.Iterations.ShouldBe(PemKeys.PassphraseIterations);
    }

    // EncryptedPrivateKeyInfo { AlgorithmIdentifier { pbes2, { { pbkdf2, { salt, iterations, prf } }, { cipher, iv } } }, data }.
    private static (PbeEncryptionAlgorithm Algorithm, HashAlgorithmName Hash, int Iterations) Pkcs8Info(byte[] der)
    {
        var outer = new AsnReader(der, AsnEncodingRules.BER).ReadSequence();
        var algorithm = outer.ReadSequence();
        algorithm.ReadObjectIdentifier().ShouldBe("1.2.840.113549.1.5.13", "PBES2");
        var pbes2 = algorithm.ReadSequence();
        var kdf = pbes2.ReadSequence();
        kdf.ReadObjectIdentifier().ShouldBe("1.2.840.113549.1.5.12", "PBKDF2");
        var kdfParams = kdf.ReadSequence();
        kdfParams.ReadOctetString();
        var iterations = (int)kdfParams.ReadInteger();
        var prf = kdfParams.ReadSequence().ReadObjectIdentifier();
        var cipher = pbes2.ReadSequence().ReadObjectIdentifier();
        return (
            cipher == "2.16.840.1.101.3.4.1.42" ? PbeEncryptionAlgorithm.Aes256Cbc : PbeEncryptionAlgorithm.Unknown,
            prf == "1.2.840.113549.2.9" ? HashAlgorithmName.SHA256 : new HashAlgorithmName(prf),
            iterations);
    }

    [Fact]
    public void TC_K5_a_plaintext_key_is_refused_naming_the_file_and_the_fix()
    {
        Plaintext();
        var source = new Source(Pass);

        var r = Load(Private, source);

        r.IsOk.ShouldBeFalse();
        r.Violation!.Message.ShouldContain(Private);
        r.Violation.Message.ShouldContain("aw setup --encrypt-key");
        source.Calls.ShouldBe(0);
    }

    [Fact]
    public void TC_K6_is_encrypted_tells_both_forms_apart_and_a_missing_or_garbage_file_is_a_violation()
    {
        Plaintext();
        PemKeys.IsEncrypted(Private).Value.ShouldBeFalse();
        Create2("enc.private.pem");
        PemKeys.IsEncrypted(Path.Combine(_dir, "enc.private.pem")).Value.ShouldBeTrue();

        var missing = PemKeys.IsEncrypted(Path.Combine(_dir, "none.pem"));
        File.WriteAllText(Path.Combine(_dir, "junk.pem"), "not a key");
        var junk = PemKeys.IsEncrypted(Path.Combine(_dir, "junk.pem"));

        missing.IsOk.ShouldBeFalse();
        junk.IsOk.ShouldBeFalse();
    }

    private void Create2(string name) =>
        SigningKeyFiles.Ensure(Path.Combine(_dir, name), Path.Combine(_dir, name + ".pub"), new Source(Pass));

    [Fact]
    public void TC_K7_encrypt_migrates_in_place_keeps_the_public_key_and_a_second_run_does_nothing()
    {
        Plaintext();
        var publicBefore = File.ReadAllText(Public);
        using var original = ECDsa.Create();
        original.ImportFromPem(File.ReadAllText(Private));
        var spki = original.ExportSubjectPublicKeyInfo();

        var first = SigningKeyFiles.Encrypt(Private, new Source(Pass));
        var second = SigningKeyFiles.Encrypt(Private, new Source(Pass));

        first.Value.ShouldBeTrue();
        second.Value.ShouldBeFalse();
        File.ReadAllText(Public).ShouldBe(publicBefore);
        PemKeys.IsEncrypted(Private).Value.ShouldBeTrue();
        using var key = Load(Private, new Source(Pass)).Value!;
        key.ExportSubjectPublicKeyInfo().ShouldBe(spki);
        SigningKeyFiles.IsOwnerOnly(Private).ShouldBeTrue();
        Directory.EnumerateFiles(_dir, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public void TC_K8_a_failure_while_migrating_leaves_the_original_and_no_temp_file()
    {
        Plaintext();
        var before = File.ReadAllText(Private);
        Stream Fails(string path)
        {
            File.WriteAllText(path, "partial");
            throw new IOException("disk full");
        }

        var r = SigningKeyFiles.Encrypt(Private, new Source(Pass), Fails);

        r.IsOk.ShouldBeFalse();
        File.ReadAllText(Private).ShouldBe(before);
        Directory.EnumerateFiles(_dir, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public void TC_K9_the_passphrase_buffer_is_zeroed_after_success_and_after_failure()
    {
        var create = new Source(Pass);
        SigningKeyFiles.Ensure(Private, Public, create);
        var good = new Source(Pass);
        using (Load(Private, good).Value!) { }
        var bad = new Source("wrong");
        Load(Private, bad).IsOk.ShouldBeFalse();

        foreach (var buffer in create.Given.Concat(good.Given).Concat(bad.Given)) buffer.ShouldAllBe(c => c == '\0');
    }

    [Fact]
    public void Ensure_keeps_an_existing_encrypted_key_and_rewrites_the_public_half_from_it()
    {
        Create();
        var privateBefore = File.ReadAllText(Private);
        File.Delete(Public);

        var again = SigningKeyFiles.Ensure(Private, Public, new Source(Pass));

        again.Created.ShouldBeFalse();
        File.ReadAllText(Private).ShouldBe(privateBefore);
        File.Exists(Public).ShouldBeTrue();
    }

    [Fact]
    public void Ensure_refuses_an_existing_plaintext_key_with_the_fix()
    {
        Plaintext();

        var e = Should.Throw<InvalidOperationException>(() => SigningKeyFiles.Ensure(Private, Public, new Source(Pass)));

        e.Message.ShouldContain("aw setup --encrypt-key");
    }

    [Fact]
    public void A_new_key_never_touches_disk_as_plaintext_when_the_passphrase_is_refused()
    {
        Should.Throw<InvalidOperationException>(() => SigningKeyFiles.Ensure(Private, Public, new Source(null, "no console")));

        File.Exists(Private).ShouldBeFalse();
    }

    [Fact]
    public void The_minter_options_accept_an_encrypted_private_key_without_a_passphrase()
    {
        Create();
        var options = new TokenOptions { PrivateKeyPath = Private, PublicKeyPath = Public };

        new MinterOptionsValidator().Validate(null, options).Succeeded.ShouldBeTrue();
    }
}
