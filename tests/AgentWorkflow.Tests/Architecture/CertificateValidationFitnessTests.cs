using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Trust is pinning only, in one audited place; any other validation hook could widen trust to a MITM.
public class CertificateValidationFitnessTests
{
    private const string Dangerous = "DangerousAcceptAnyServerCertificateValidator";

    private static readonly string[] ValidationHooks =
    [
        "ServerCertificateCustomValidationCallback",
        "RemoteCertificateValidationCallback",
        "ServerCertificateValidationCallback",
        Dangerous,
    ];

    private static readonly string PinningFile = Path.Combine(
        "src", "AgentWorkflow.Infrastructure", "Obsidian", "Transport", "PinnedCertificateHandlerFactory.cs");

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
    public void Certificate_validation_hooks_exist_only_in_the_pinning_factory() =>
        Sources().Where(s => s.Path != PinningFile
                && ValidationHooks.Any(h => s.Text.Contains(h, StringComparison.Ordinal)))
            .Select(s => s.Path)
            .ShouldBeEmpty();
}
