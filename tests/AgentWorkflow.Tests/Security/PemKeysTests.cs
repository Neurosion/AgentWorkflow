using System.Security.Cryptography;
using AgentWorkflow.Application.Security;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

public sealed class PemKeysTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-pem-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void A_p256_public_key_loads() =>
        PemKeys.Problem("PublicKeyPath", TestKeys.Primary.PublicKeyPath, PemKeys.PublicLabels).ShouldBeNull();

    // Same 256-bit size as P-256, different curve: a size check alone would accept it.
    // Fixed key bytes: macOS cannot generate brainpool keys, but its refusal of one must hold.
    private const string BrainpoolP256r1PublicPem = """
        -----BEGIN PUBLIC KEY-----
        MFowFAYHKoZIzj0CAQYJKyQDAwIIAQEHA0IABIcvV+EDd5228Y3tjNxena3anKBk
        ne8ZFZK/Orb9N0wzNoH8zo67TmbEDH27SP45MxaPUBY6QwFp6aVUZ0vE7dM=
        -----END PUBLIC KEY-----
        """;

    [Fact]
    public void A_256_bit_key_on_another_curve_is_refused()
    {
        var path = Path.Combine(_dir, "brainpool.public.pem");
        File.WriteAllText(path, BrainpoolP256r1PublicPem);

        PemKeys.Problem("PublicKeyPath", path, PemKeys.PublicLabels).ShouldBe($"PublicKeyPath '{path}' must hold a P-256 key for es256.");
    }

    [Theory]
    [InlineData("1.2.840.10045.3.1.7", null, true)]
    [InlineData(null, "nistP256", true)]
    [InlineData(null, "ECDSA_P256", true)]
    [InlineData(null, null, true)]
    [InlineData("1.3.132.0.10", "secp256k1", false)]
    [InlineData("1.3.36.3.3.2.8.1.1.7", null, false)]
    [InlineData(null, "brainpoolP256r1", false)]
    public void Only_a_curve_known_to_be_something_else_is_rejected(string? oid, string? friendly, bool accepted)
    {
        var curve = !string.IsNullOrEmpty(oid) ? ECCurve.CreateFromValue(oid)
            : !string.IsNullOrEmpty(friendly) ? ECCurve.CreateFromFriendlyName(friendly)
            : default;

        PemKeys.IsNistP256(curve).ShouldBe(accepted);
    }

    [Fact]
    public void A_p384_key_is_refused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var path = Path.Combine(_dir, "p384.public.pem");
        File.WriteAllText(path, key.ExportSubjectPublicKeyInfoPem());

        PemKeys.Problem("PublicKeyPath", path, PemKeys.PublicLabels).ShouldBe($"PublicKeyPath '{path}' must hold a P-256 key for es256.");
    }

    // The curve is read from the key's DER before the OS imports it, so a curve the platform cannot hold (PlatformNotSupportedException)
    // is still reported as a wrong curve, not a platform fault.
    [Theory]
    [InlineData("PUBLIC KEY")]
    [InlineData("PRIVATE KEY")]
    [InlineData("EC PRIVATE KEY")]
    public void The_curve_oid_is_read_from_every_key_encoding(string label)
    {
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);

        Oid(p256, label).ShouldBe("1.2.840.10045.3.1.7");
        Oid(p384, label).ShouldBe("1.3.132.0.34");
    }

    [Fact]
    public void An_unreadable_der_has_no_curve_oid()
    {
        const string text = "-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----";
        PemEncoding.TryFind(text, out var fields).ShouldBeTrue();

        PemKeys.CurveOid(text, fields, "PUBLIC KEY").ShouldBeNull();
    }

    private static string? Oid(ECDsa key, string label)
    {
        var text = label switch
        {
            "PUBLIC KEY" => key.ExportSubjectPublicKeyInfoPem(),
            "PRIVATE KEY" => key.ExportPkcs8PrivateKeyPem(),
            _ => key.ExportECPrivateKeyPem(),
        };
        PemEncoding.TryFind(text, out var fields).ShouldBeTrue();
        return PemKeys.CurveOid(text, fields, label);
    }
}
