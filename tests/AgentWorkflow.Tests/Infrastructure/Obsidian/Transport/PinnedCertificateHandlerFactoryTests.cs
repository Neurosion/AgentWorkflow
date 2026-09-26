using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;

public sealed class PinnedCertificateHandlerFactoryTests : IDisposable
{
    private readonly X509Certificate2 _pluginCert = SelfSigned("CN=127.0.0.1");
    private readonly X509Certificate2 _otherCert = SelfSigned("CN=127.0.0.1");
    private readonly ObsidianOptions _options = new();

    public void Dispose()
    {
        _pluginCert.Dispose();
        _otherCert.Dispose();
    }

    private static X509Certificate2 SelfSigned(string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static string Sha256(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    private bool Accepts(X509Certificate2? cert, SslPolicyErrors errors)
    {
        var monitor = Substitute.For<IOptionsMonitor<ObsidianOptions>>();
        monitor.CurrentValue.Returns(_ => _options);
        using var handler = new PinnedCertificateHandlerFactory(monitor).Create();
        var callback = handler.SslOptions.RemoteCertificateValidationCallback.ShouldNotBeNull();
        using var chain = new X509Chain();
        return callback(this, cert, chain, errors);
    }

    [Fact]
    public void Pinned_self_signed_leaf_is_accepted()
    {
        _options.CertificateThumbprint = Sha256(_pluginCert);

        Accepts(_pluginCert, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeTrue();
    }

    [Fact]
    public void Pin_is_case_insensitive()
    {
        _options.CertificateThumbprint = Sha256(_pluginCert).ToLowerInvariant();

        Accepts(_pluginCert, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeTrue();
    }

    [Fact]
    public void Other_certificate_is_rejected()
    {
        _options.CertificateThumbprint = Sha256(_pluginCert);

        Accepts(_otherCert, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeFalse();
    }

    [Fact]
    public void Sha1_thumbprint_does_not_pin()
    {
        _options.CertificateThumbprint = _pluginCert.Thumbprint;

        Accepts(_pluginCert, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeFalse();
    }

    [Fact]
    public void Without_pin_untrusted_certificate_is_rejected() =>
        Accepts(_pluginCert, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeFalse();

    [Fact]
    public void Missing_certificate_is_rejected()
    {
        _options.CertificateThumbprint = Sha256(_pluginCert);

        Accepts(null, SslPolicyErrors.RemoteCertificateNotAvailable).ShouldBeFalse();
    }

    [Fact]
    public void Without_pin_normally_valid_certificate_is_accepted() =>
        Accepts(_otherCert, SslPolicyErrors.None).ShouldBeTrue();

    [Fact]
    public void With_pin_normally_valid_other_certificate_is_rejected()
    {
        _options.CertificateThumbprint = Sha256(_pluginCert);

        Accepts(_otherCert, SslPolicyErrors.None).ShouldBeFalse();
    }

    [Fact]
    public void With_pin_normally_valid_pinned_certificate_is_accepted()
    {
        _options.CertificateThumbprint = Sha256(_pluginCert);

        Accepts(_pluginCert, SslPolicyErrors.None).ShouldBeTrue();
    }

    [Fact]
    public void Pinned_leaf_is_accepted_despite_name_mismatch()
    {
        _options.CertificateThumbprint = Sha256(_pluginCert);

        Accepts(_pluginCert, SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors)
            .ShouldBeTrue();
    }

    [Fact]
    public void Pin_change_applies_to_the_next_handshake()
    {
        _options.CertificateThumbprint = Sha256(_otherCert);
        Accepts(_pluginCert, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeFalse();

        _options.CertificateThumbprint = Sha256(_pluginCert);
        Accepts(_pluginCert, SslPolicyErrors.RemoteCertificateChainErrors).ShouldBeTrue();
    }
}
