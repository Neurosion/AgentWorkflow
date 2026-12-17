using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Obsidian is reached through its CLI, so no certificate is pinned; a validation hook anywhere could widen trust to a MITM.
public class CertificateValidationFitnessTests
{
    private const string Dangerous = "DangerousAcceptAnyServerCertificateValidator";

    private static readonly string[] ValidationHooks =
    [
        "ServerCertificateCustomValidationCallback",
        "RemoteCertificateValidationCallback",
        "ServerCertificateValidationCallback",
        "userCertificateValidationCallback",
        // Positional SslStream ctor args carry no banned name.
        "SslStream",
        // Chain policy widens trust without any callback.
        "CertificateChainPolicy",
        "CustomTrustStore",
        "X509ChainTrustMode",
        Dangerous,
    ];

    private static IEnumerable<(string Path, string Text)> Sources() =>
        Directory.EnumerateDirectories(Path.Combine(SourceTree.Root, "src"))
            .SelectMany(dir => SourceTree.CSharpFiles(Path.GetFileName(dir)))
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f), File.ReadAllText(f)));

    [Fact]
    public void Source_never_disables_server_certificate_validation() =>
        Sources().Where(s => s.Text.Contains(Dangerous, StringComparison.Ordinal))
            .Select(s => s.Path)
            .ShouldBeEmpty();

    [Fact]
    public void No_source_holds_a_certificate_validation_hook() =>
        Sources().Where(s => ValidationHooks.Any(h => s.Text.Contains(h, StringComparison.Ordinal)))
            .Select(s => s.Path)
            .ShouldBeEmpty();
}
