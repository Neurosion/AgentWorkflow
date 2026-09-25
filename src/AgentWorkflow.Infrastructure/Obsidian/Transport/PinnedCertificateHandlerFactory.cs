using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Infrastructure.Obsidian.Transport;

// The plugin serves a self-signed cert: trust it by pinning its exact SHA-256 hash, never by disabling validation.
public sealed class PinnedCertificateHandlerFactory(IOptionsMonitor<ObsidianOptions> options)
{
    public SocketsHttpHandler Create() => new()
    {
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = Validate },
    };

    // Pin read per handshake so a rotated cert applies to the next new connection.
    // A set pin replaces CA trust entirely: a corp/local root must not be able to MITM the pinned host.
    private bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        var pin = options.CurrentValue.CertificateThumbprint;
        if (string.IsNullOrEmpty(pin))
        {
            return errors == SslPolicyErrors.None;
        }

        return certificate is not null
            && string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase);
    }
}
