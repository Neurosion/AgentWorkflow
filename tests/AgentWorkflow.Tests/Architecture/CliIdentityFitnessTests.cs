using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Docs;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// The CLI takes identity from the Identity settings only: the ad hoc token flags, env vars and file format are gone.
public class CliIdentityFitnessTests
{
    private static readonly Regex Removed = new(
        @"--token\b|--token-file|--as\b|\bAW_TOKEN\b|\bAW_TOKEN_FILE\b|\bAW_ROLE\b|\bTokenSource\b|UsesConnectionIdentity",
        RegexOptions.Compiled);

    [Fact]
    public void The_removed_token_inputs_appear_nowhere_in_src_or_the_shipped_docs()
    {
        var sources = Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
        var files = sources.Concat(ShippedDocs.Files().Select(f => Path.Combine(SourceTree.Root, f)));

        var hits = files.SelectMany(f => File.ReadLines(f).Select((line, i) => (f, i, line)).Where(x => Removed.IsMatch(x.line)))
            .Select(x => $"{Path.GetRelativePath(SourceTree.Root, x.f)}:{x.i + 1}")
            .ToList();

        hits.ShouldBeEmpty();
    }

    // A server never holds a signing key: only the CLI's ToolHost registers the signer that turns settings into a credential.
    [Fact]
    public void Only_the_cli_registers_an_identity_signer()
    {
        var registrations = new[] { "AgentWorkflow.Mcp", "AgentWorkflow.Composition", "AgentWorkflow.Application", "AgentWorkflow.Core" }
            .SelectMany(SourceTree.CSharpFiles)
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"(Add(Singleton|Scoped|Transient)|TryAdd(Singleton|Scoped|Transient|Enumerable))(<[^>]*IIdentitySigner|\(typeof\(IIdentitySigner)|ServiceDescriptor\s*\.\s*\w+(<[^>]*IIdentitySigner|\(typeof\(IIdentitySigner)"))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f));

        registrations.ShouldBeEmpty();
        SourceTree.CSharpFiles("AgentWorkflow.Mcp").Where(f => File.ReadAllText(f).Contains("IIdentitySigner")).ShouldBeEmpty();
        SourceTree.CSharpFiles("AgentWorkflow.Cli").Count(f => File.ReadAllText(f).Contains("AddSingleton<IIdentitySigner")).ShouldBe(1);
    }
}
