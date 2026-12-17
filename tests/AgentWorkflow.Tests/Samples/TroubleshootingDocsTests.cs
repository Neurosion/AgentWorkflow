using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Integration;
using AgentWorkflow.Tests.Mcp.Reading;
using AgentWorkflow.Tests.Security;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// An operator searches the user guide for the text on screen: every symptom there has to be what the product prints for that cause.
public sealed partial class TroubleshootingDocsTests : IDisposable
{
    private const string Guide = "docs/user-guide.md";

    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-troubleshoot").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [GeneratedRegex(@"^\| `(?<symptom>[^`]+)` \|")]
    private static partial Regex Row();

    private static string Read(string file) => File.ReadAllText(Path.Combine(SourceTree.Root, file)).ReplaceLineEndings("\n");

    private static string Section(string heading) =>
        Read(Guide).Split("\n## ").Single(s => s.StartsWith(heading + "\n", StringComparison.Ordinal));

    private static List<string> TableLines() => [.. Section("Troubleshooting by message").Split('\n').Where(l => l.StartsWith('|'))];

    public static TheoryData<string> Symptoms() => new(TableLines().Skip(2).Select(l => Row().Match(l).Groups["symptom"].Value));

    // TC-O1
    [Fact]
    public void Troubleshooting_SymptomsExist()
    {
        var source = Directory.EnumerateFiles(Path.Combine(SourceTree.Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Select(File.ReadAllText).ToList();
        var lines = TableLines();

        lines[0].ShouldBe("| Symptom (exact text) | Cause | Fix |");
        lines.Count.ShouldBeGreaterThan(2);
        foreach (var line in lines.Skip(2))
        {
            var symptom = Row().Match(line).Groups["symptom"].Value;
            symptom.ShouldNotBeEmpty(line);
            source.ShouldContain(text => text.Contains(symptom, StringComparison.Ordinal), $"nothing in src prints '{symptom}'");
        }
    }

    // TC-O2: a row with no reproduction here, or a reproduction with no row, fails.
    [Fact]
    public void Every_row_has_a_reproduction() =>
        Causes().Keys.ShouldBe(Symptoms().Select(row => row.Data), ignoreOrder: true);

    // TC-O2
    [Theory]
    [MemberData(nameof(Symptoms))]
    public async Task Troubleshooting_Reproduce(string symptom)
    {
        var emitted = await Causes()[symptom]();

        emitted.Contains(symptom, StringComparison.Ordinal).ShouldBeTrue(emitted);
    }

    // TC-O3
    [Fact]
    public void OperatorDocs_Sections()
    {
        var supported = Section("Supported systems");
        foreach (var required in new[] { "Windows", "Linux", "macOS", ".NET 10 SDK" })
        {
            supported.ShouldContain(required);
        }

        var verify = Section("Check the install");
        verify.ShouldContain("aw --version");
        verify.ShouldContain("aw validate-workflow --file");
        verify.ShouldContain("aw list --env-file .agentworkflow/local.env");

        var uninstall = Section("Uninstall");
        foreach (var required in new[] { "dotnet tool uninstall --global AgentWorkflow.Cli", "`.agentworkflow/`", "`workflow-operator`", "`AgentWorkflow.Mcp`", "`<!-- agentworkflow:begin -->`", "`~/.agentworkflow/keys/`" })
        {
            uninstall.ShouldContain(required);
        }
    }

    // The documented RIDs are the ones the release builds.
    [Fact]
    public void Supported_systems_are_the_released_ones()
    {
        var rids = Regex.Match(Read("src/AgentWorkflow.Cli/AgentWorkflow.Cli.csproj"), "<RuntimeIdentifiers>(?<rids>[^<]+)<").Groups["rids"].Value.Split(';');

        Regex.Matches(Section("Supported systems"), "`(?<rid>(?:win|osx|linux)-[a-z0-9-]+)`").Select(m => m.Groups["rid"].Value)
            .ShouldBe(rids, ignoreOrder: true);
    }

    // The release-binary route has no `dotnet`: the documented option has to take it out of both server entries.
    [Fact]
    public void Without_the_SDK_the_documented_setup_option_launches_the_server_binary()
    {
        var option = Regex.Match(Section("Supported systems"), "aw setup (?<option>--[A-Za-z:]+) <").Groups["option"].Value;
        option.ShouldNotBeEmpty();
        var project = Directory.CreateDirectory(Path.Combine(_dir, "project")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "aw.exe" : "aw"), "");
        var server = Path.Combine(bin, "AgentWorkflow.Mcp");
        var stderr = new StringWriter();

        var exit = SetupCommand.Run(["--client", "claude", "--dir", project, "--keys-dir", Path.Combine(_dir, "keys"), option, server],
            new BlockOnlyAssets(), ClientProfile.Embedded(), new StringWriter(), stderr, null, bin, passphrase: new FixedPassphrase());

        exit.ShouldBe(0, stderr.ToString());
        var servers = JsonNode.Parse(File.ReadAllText(Path.Combine(project, ".mcp.json")))!["mcpServers"]!.AsObject();
        servers.Select(s => (s.Key, s.Value!["command"]!.GetValue<string>()))
            .ShouldBe([("workflow", server), ("workflow-operator", server)], ignoreOrder: true);
    }

    // Setup ships this copy with the plugin.
    [Fact]
    public void The_user_guide_plugin_copy_equals_the_source_doc() =>
        Read("samples/claude-code/plugin/docs/user-guide.md").ShouldBe(Read(Guide));

    // Symptom -> the documented cause, run against the built product; the result is what the operator would see.
    private Dictionary<string, Func<Task<string>>> Causes() => new()
    {
        ["is not on PATH"] = () => Aw(new() { ["PATH"] = _dir }, "setup", "--dir", Path.Combine(_dir, "project"), "--keys-dir", Path.Combine(_dir, "keys")),
        ["env file not found:"] = () => Server(Configured(), "--env-file", Path.Combine(_dir, "local.env")),
        ["does not exist. Create it, or point Root at an existing folder."] = () =>
            Server(new(Configured()) { ["Store__File__Root"] = Path.Combine(_dir, "gone") }),
        ["cannot read schema"] = () =>
        {
            var workflow = Path.Combine(_dir, "default.workflow.yaml");
            File.Copy(Path.Combine(SourceTree.Root, "samples", "getting-started.workflow.yaml"), workflow);
            return Aw([], "validate-workflow", "--file", workflow);
        },
        ["Token expired at"] = () => Claim(TestTokens.Mint("default", "dev", "a", new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(-2)))),
        ["Token not recognised (bad signature"] = () => Claim(SignedTokenMinter.Ecdsa(
            Options.Create(new TokenOptions { PrivateKeyPath = TestKeys.Other.PrivateKeyPath, Lifetime = TimeSpan.FromHours(1) }),
            TimeProvider.System).Mint(new TokenClaims("default", "dev", "a"))),
        ["is not valid:"] = () => Server(new(Configured())
        {
            ["Identity__Credential"] = TestTokens.Mint("default", "dev", "a", new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(-2))),
        }),
        ["and no signing key"] = () =>
        {
            var publicKey = Path.Combine(_dir, "other-machine.public.pem");
            File.Copy(TestKeys.Primary.PublicKeyPath, publicKey);
            return Aw(new(Configured()) { ["Session__PublicKeyPath"] = publicKey }, "list", "--Identity:Role", "dev");
        },
        ["no console for the signing key passphrase"] = () => Aw(Signing(), "mint", "dev"),
        ["wrong passphrase or damaged key file"] = () =>
            Aw(new(Signing()) { ["Session__Passphrase__From"] = "env", ["AW_SIGNING_PASSPHRASE"] = "not-the-passphrase" }, "mint", "dev"),
        ["No ready task for role"] = () => Claim(TestTokens.Mint("default", "dev", "a")),
        ["stale-token"] = SecondWriter,
    };

    private Dictionary<string, string?> Configured() =>
        RealServer.ChildEnvironment(_dir, Path.Combine(TestFixtures.Dir, "server-engine.yaml"));

    private Dictionary<string, string?> Signing() => new(Configured()) { ["Session__PrivateKeyPath"] = TestKeys.Primary.EncryptedPrivateKeyPath };

    private static async Task<string> Claim(string token)
    {
        await using var server = await TestServer.StartAsync(TestServer.Config(), replace: null, token);
        var reply = await server.CallAsync("claim_next");
        return TestServer.Json(reply).GetRawText();
    }

    // Two writers holding the same read of one item: the second is refused.
    private async Task<string> SecondWriter()
    {
        var store = new FileStateStore(_dir);
        var read = (await store.Seed(new ItemSnapshot("A-1", "open", new Dictionary<string, object?>(), 0), Ct)).Value!;
        (await store.Apply(read.Id, read.Token, [new SetState("doing")], Ct)).IsOk.ShouldBeTrue();

        var second = await store.Apply(read.Id, read.Token, [new SetState("done")], Ct);

        return second.Violation!.Code;
    }

    private Task<string> Aw(Dictionary<string, string?> environment, params string[] args) => Run("AgentWorkflow.Cli.dll", environment, args);

    private Task<string> Server(Dictionary<string, string?> environment, params string[] args) => Run("AgentWorkflow.Mcp.dll", environment, args);

    // The built executable, with only the given settings and no console: stdout and stderr together.
    private async Task<string> Run(string dll, Dictionary<string, string?> environment, string[] args)
    {
        var info = new ProcessStartInfo(RealServer.Dotnet)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _dir,
        };
        foreach (var argument in (string[])[Path.Combine(AppContext.BaseDirectory, dll), .. args])
        {
            info.ArgumentList.Add(argument);
        }

        var inherited = info.Environment.Keys.Where(k => k.Contains("__", StringComparison.Ordinal) || k.StartsWith("AW_", StringComparison.Ordinal)).ToList();
        foreach (var key in inherited)
        {
            info.Environment.Remove(key);
        }

        foreach (var (key, value) in environment)
        {
            info.Environment[key] = value;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = Process.Start(info)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);

            return await stdout + await stderr;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    private sealed class BlockOnlyAssets : ISetupAssets
    {
        public IReadOnlyDictionary<string, string> Docs { get; } = new Dictionary<string, string> { ["agent-block.md"] = "BLOCK" };

        public IReadOnlyDictionary<string, string> Skills { get; } = new Dictionary<string, string>();
    }

    private sealed class FixedPassphrase : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => Outcome.Ok("unit-test passphrase".ToCharArray());
    }
}
