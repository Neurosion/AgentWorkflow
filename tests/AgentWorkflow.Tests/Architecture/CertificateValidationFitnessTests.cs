using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// The plugin's self-signed cert is trusted by pinning only; disabling validation would accept any MITM.
public class CertificateValidationFitnessTests
{
    private const string Forbidden = "DangerousAcceptAnyServerCertificateValidator";

    [Fact]
    public void Source_never_disables_server_certificate_validation()
    {
        var offenders = Directory.EnumerateDirectories(Path.Combine(SourceTree.Root, "src"))
            .SelectMany(dir => SourceTree.CSharpFiles(Path.GetFileName(dir)))
            .Where(f => File.ReadAllText(f).Contains(Forbidden, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f));

        offenders.ShouldBeEmpty();
    }
}
