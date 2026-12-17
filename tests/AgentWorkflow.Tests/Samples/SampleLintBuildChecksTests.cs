using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Core.Tests;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The sample `lint` and `build` commands, run for real over a one-file project: a refusal quotes the failing file's error line.
public sealed class SampleLintBuildChecksTests : IDisposable
{
    private const string Story = "S-1";
    private const string Csproj = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup></Project>";
    private const string Editorconfig = "root = true\n[*.cs]\nindent_style = space\nindent_size = 4\ncsharp_new_line_before_open_brace = all\n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HostLayout _host = new(Path.Combine(Path.GetTempPath(), "aw-lint-build-" + Guid.NewGuid().ToString("N")));

    public void Dispose() => SampleRepo.DeleteRoot(_host.RepoRoot);

    private async Task<Outcome<CommandResult>> Run(string command, string source)
    {
        var tree = _host.Worktree(Story);
        Directory.CreateDirectory(tree);
        File.WriteAllText(Path.Combine(tree, "Fixture.csproj"), Csproj);
        File.WriteAllText(Path.Combine(tree, ".editorconfig"), Editorconfig);
        File.WriteAllText(Path.Combine(tree, "Bad421.cs"), source);
        var spec = SampleRepo.Catalog(_host).Specs().Single(s => s.Name == command);
        var item = new ItemSnapshot(Story, "backlog", new Dictionary<string, object?>(), 0);

        return await spec.Run(new CommandContext(item, "dev", new Dictionary<string, object?>(), new NoWrites()), Ct);
    }

    private static string Quoted(Violation violation) =>
        violation.Message[violation.Message.IndexOf(" matched: ", StringComparison.Ordinal)..];

    // TC20
    [Fact]
    public async Task A_lint_failure_quotes_the_file_with_its_format_error()
    {
        var result = await Run("lint", "class Bad421\n{\n          int x;\n}\n");

        result.IsOk.ShouldBeFalse();
        result.Violation!.Message.ShouldContain("Lint check");
        Quoted(result.Violation).ShouldContain("Bad421.cs");
    }

    // TC21
    [Fact]
    public async Task A_build_failure_quotes_the_compiler_error_line()
    {
        var result = await Run("build", "class Bad421 { int x }\n");

        result.IsOk.ShouldBeFalse();
        result.Violation!.Message.ShouldContain("Build check");
        Quoted(result.Violation).ShouldContain("Bad421.cs");
        Quoted(result.Violation).ShouldContain(": error CS");
    }

    private sealed class NoWrites : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }
}
