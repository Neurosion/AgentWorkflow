using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWorkflow.Application;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// A newcomer has a clone and README.md, which sends them to docs/getting-started.md; other install routes live in docs/user-guide.md. What these files tell them to type and copy has to work.
public sealed partial class NewcomerDocsTests : IDisposable
{
    private const string Readme = "README.md";
    private const string GettingStarted = "docs/getting-started.md";
    private const string UserGuide = "docs/user-guide.md";
    private const string CliPackage = "AgentWorkflow.Cli";
    private const string ServerPackage = "AgentWorkflow.Mcp";

    private readonly string _temp = Directory.CreateTempSubdirectory("aw-newcomer").FullName;

    public void Dispose() => TempFolder.Delete(_temp);

    [GeneratedRegex(@"```(?<lang>\w*)\n(?<body>.*?)```", RegexOptions.Singleline)]
    private static partial Regex Fence();

    [GeneratedRegex(@"output:\r?\n\s+schema: (?<path>\S+)")]
    private static partial Regex SchemaRef();

    [GeneratedRegex(@"dotnet pack AgentWorkflow/(?<project>\S+)")]
    private static partial Regex PackCommand();

    [GeneratedRegex(@"dotnet tool (?:install|update|uninstall)\b[^`\n]*")]
    private static partial Regex ToolCommand();

    private static string Read(string file) => File.ReadAllText(Path.Combine(SourceTree.Root, file)).ReplaceLineEndings("\n");

    private static List<string> Blocks(string doc, string lang) =>
        [.. Fence().Matches(doc).Where(m => m.Groups["lang"].Value == lang).Select(m => m.Groups["body"].Value)];

    // TC-N3
    [Fact]
    public void SchemaStep_Present()
    {
        const string file = GettingStarted;
        var doc = Read(file);
        var named = SchemaRef().Match(Blocks(doc, "yaml").First()).Groups["path"].Value;
        var source = "samples/" + named;
        var target = "workflows/" + named;

        File.Exists(Path.Combine(SourceTree.Root, source)).ShouldBeTrue(source);
        doc.ShouldContain("`workflows/default.workflow.yaml`");
        Regex.IsMatch(doc, $@"Copy [^\n]*`{Regex.Escape(source)}`[^\n]* to `{Regex.Escape(target)}`")
            .ShouldBeTrue($"{file} must tell the reader to copy `{source}` to `{target}`");
    }

    // TC-N4
    [Fact]
    public void GettingStartedExample_IsCompleteFile()
    {
        var example = Blocks(Read(GettingStarted), "yaml").ShouldHaveSingleItem();

        example.ShouldBe(Read("samples/getting-started.workflow.yaml"));
        foreach (var key in new[] { "root:", "create:", "label:", "parts:" })
        {
            example.ShouldContain(key);
        }
    }

    private static string WithoutStringsAndComments(string line) =>
        Regex.Replace(Regex.Replace(line, @"\s#.*$", ""), "\"(?:[^\"\\\\]|\\\\.)*\"|'[^']*'", "");

    private static bool HasFlowMap(string yamlLine) => WithoutStringsAndComments(yamlLine).Contains('{');

    // TC-L1
    [Fact]
    public void GettingStartedExample_HasNoFlowMaps()
    {
        HasFlowMap("  leave: {if: {lease-claimed-by: true}, do: [lease-release]}   # only the holder moves on").ShouldBeTrue("the scanner must flag the old line");
        HasFlowMap("roles: [dev, reviewer, human]").ShouldBeFalse();
        HasFlowMap("  title: {type: string, pattern: \"\\\\S\"}").ShouldBeTrue();

        var example = Blocks(Read(GettingStarted), "yaml").ShouldHaveSingleItem();
        example.Split('\n').Where(HasFlowMap).ShouldBeEmpty();
        Read("samples/getting-started.workflow.yaml").Split('\n').Where(HasFlowMap).ShouldBeEmpty();
    }

    private static int KeysOnLine(string jsonLine) => Regex.Matches(jsonLine, "\"(?:[^\"\\\\]|\\\\.)*\"\\s*:").Count;

    // TC-L3
    [Fact]
    public void GettingStarted_Json_HasOneKeyPerLine()
    {
        KeysOnLine("{ \"item\": \"DEMO-1\", \"trigger\": \"approve\", \"output\": {} }").ShouldBe(3, "the scanner must flag the old line");
        KeysOnLine("{ \"include\": [\"moves\"] }").ShouldBe(1);
        KeysOnLine("{}").ShouldBe(0);

        var lines = Blocks(Read(GettingStarted), "json").SelectMany(b => b.Split('\n')).ToList();
        lines.ShouldNotBeEmpty();
        lines.Where(l => KeysOnLine(l) > 1).ShouldBeEmpty();
    }

    [GeneratedRegex(@"(?:>\s*|--env-file\s+)(?<path>[^\s'""]+\.env)\b")]
    private static partial Regex TokenFile();

    // TC-F3
    [Fact]
    public void GettingStarted_TokenFiles_SitUnderAgentworkflowFolder()
    {
        TokenFile().Matches("aw mint dev --format env > dev.env").Select(m => m.Groups["path"].Value).ShouldBe(["dev.env"], "the scanner must flag the old line");

        var paths = Blocks(Read(GettingStarted), "sh").SelectMany(b => b.Split('\n'))
            .Where(l => l.Contains("aw ")).SelectMany(l => TokenFile().Matches(l).Select(m => m.Groups["path"].Value)).ToList();
        paths.ShouldNotBeEmpty();
        paths.Where(p => !p.StartsWith(".agentworkflow/", StringComparison.Ordinal)).ShouldBeEmpty();
    }

    // TC-L5
    [Fact]
    public void LineMeaningTable_HasNoFlowMapsAndNamesRelease()
    {
        var table = Read(GettingStarted).Split("| Line | Meaning |\n")[1].Split("\n\n")[0].Split('\n').Where(l => l.StartsWith("| `")).ToList();

        table.ShouldContain(r => r.StartsWith("| `release`"));
        table.Where(r => r.Split('|')[1].Contains('{')).ShouldBeEmpty();
    }

    // TC-N5
    [Theory]
    [InlineData(Readme, false)]
    [InlineData(GettingStarted, true)]
    public void CloneRoute_CrossPlatform(string file, bool showsUpdate)
    {
        var doc = Read(file);
        var commands = string.Join('\n', Blocks(doc, "sh"));

        PackCommand().Matches(commands).Select(m => m.Groups["project"].Value).Distinct()
            .ShouldBe(["src/" + CliPackage, "src/" + ServerPackage], ignoreOrder: true);
        foreach (var project in PackCommand().Matches(commands).Select(m => m.Groups["project"].Value))
        {
            Directory.Exists(Path.Combine(SourceTree.Root, project)).ShouldBeTrue(project);
        }

        commands.ShouldContain($"dotnet tool install --global {CliPackage} --prerelease --add-source aw-feed");
        if (showsUpdate)
        {
            commands.ShouldContain($"dotnet tool update --global {CliPackage} --prerelease --add-source aw-feed");
        }

        commands.ShouldContain("aw setup --source <feed>");
        // The Windows `aw` shim strips quotes inside an argument, so JSON is passed from a file.
        commands.ShouldNotContain("'{\"");
        doc.ShouldNotContain(".ps1");
        doc.ShouldNotContain("$env:");
        commands.Split('\n').ShouldNotContain(line => line.TrimEnd().EndsWith('`'), $"{file} continues a line with a backtick");
    }

    // Beyond the plan's cases: a command naming a role the walkthrough workflow lacks is refused at session start.
    [Fact]
    public void CommandRoles_AreWorkflowRoles()
    {
        var doc = Read(GettingStarted);
        var declared = Regex.Match(Blocks(doc, "yaml").First(), @"^roles: \[(?<roles>[^\]]+)\]", RegexOptions.Multiline).Groups["roles"].Value.Split(", ");

        var named = Regex.Matches(doc, @"(?:--Identity:Role|--role|aw mint) (?<role>[a-z]+)").Select(m => m.Groups["role"].Value).ToList();

        named.ShouldNotBeEmpty();
        named.ShouldBeSubsetOf(declared);
    }

    // TC-N6
    [Fact]
    public void Readme_ProblemFirstAndLinks()
    {
        var doc = Read(Readme);
        var first = doc.Split("\n## ")[1];

        first.ShouldStartWith("The problem\n");
        doc.ShouldContain("\n## How it works\n");
        foreach (var link in new[] { "docs/getting-started.md", "docs/getting-started.md#install-aw", "docs/getting-started.md#1-save-the-workflow", "docs/user-guide.md#setup", "docs/dev-setup.md", "docs/architecture.md" })
        {
            doc.ShouldContain($"]({link}");
            var parts = link.Split('#');
            var target = Path.Combine(SourceTree.Root, parts[0]);
            File.Exists(target).ShouldBeTrue(link);
            if (parts.Length > 1)
            {
                Slugs(File.ReadAllText(target)).ShouldContain(parts[1], link);
            }
        }
    }

    // The quick start runs setup with no workflow file, so its tokens name kanban roles.
    [Fact]
    public void ReadmeQuickStartRoles_AreKanbanRoles()
    {
        var kanban = Regex.Match(Read("samples/kanban.workflow.yaml"), @"^roles: \[(?<roles>[^\]]+)\]", RegexOptions.Multiline).Groups["roles"].Value.Split(", ");
        var named = Regex.Matches(Read(Readme), @"--role (?<role>[a-z]+)").Select(m => m.Groups["role"].Value).ToList();

        named.ShouldNotBeEmpty();
        named.ShouldBeSubsetOf(kanban);
    }

    // GitHub heading anchors: lowercase, punctuation dropped, spaces to hyphens.
    private static List<string> Slugs(string doc) =>
        [.. Regex.Matches(doc, @"^#+ (?<title>.+)$", RegexOptions.Multiline)
            .Select(m => Regex.Replace(m.Groups["title"].Value.Trim().ToLowerInvariant(), @"[^a-z0-9 \-]", "").Replace(' ', '-'))];

    // TC-N7
    [Fact]
    public void PackageNames_GettingStarted()
    {
        var doc = Read(GettingStarted);

        doc.ShouldContain($"`aw` is the command from the `{CliPackage}` package");
        foreach (var command in ToolCommand().Matches(doc).Select(m => m.Value))
        {
            command.ShouldContain(CliPackage);
        }

        doc.Split("\n\n").Where(p => p.Contains("mint", StringComparison.OrdinalIgnoreCase))
            .ShouldAllBe(p => !p.Contains(ServerPackage, StringComparison.Ordinal));
    }

    // The cases below hold the hand-written install entries and download names to what setup and the release produce.
    [Fact]
    public void UserGuideEntry_IsTheEntrySetupWrites()
    {
        var (dir, servers) = Setup();
        var documented = Entry(UserGuide);
        var written = servers["workflow"]!;

        documented["command"]!.GetValue<string>().ShouldBe(written["command"]!.GetValue<string>());
        Args(documented).Select(a => a == "/abs/project/.agentworkflow/local.env" ? Path.Combine(dir, ".agentworkflow", "local.env") : a)
            .ShouldBe(Args(written));
    }

    [Fact]
    public void UserGuide_NamesEveryEntryAndTypeSetupWrites()
    {
        var (_, servers) = Setup();
        var guide = Read(UserGuide);
        var section = guide[guide.IndexOf("\n### 3. Your AI tool", StringComparison.Ordinal)..guide.IndexOf("\n#### Optional hooks", StringComparison.Ordinal)];
        var operatorArgs = Args(servers["workflow-operator"]!).Except(Args(servers["workflow"]!)).ToList();

        foreach (var name in servers.Select(s => s.Key))
        {
            section.ShouldContain($"`{name}`");
        }

        section.ShouldContain($"`{string.Join(' ', operatorArgs)}`");
        foreach (var client in ClientProfile.Embedded())
        {
            var row = section.Split('\n').Single(l => l.StartsWith($"| `{client.Name}` |", StringComparison.Ordinal));
            row.Contains("`type: stdio`", StringComparison.Ordinal).ShouldBe(client.Type == "stdio", row);
        }
    }

    [Fact]
    public void UserGuideFeedStep_PutsTheFeedWhereSetupDoes()
    {
        var args = Args(Setup("--source", "<feed>").Servers["workflow"]!);

        args[args.IndexOf("--yes") - 2].ShouldBe("--add-source");
        Read(UserGuide).ShouldContain("Add `\"--add-source\", \"<feed>\"` to `\"args\"`, before `\"--yes\"`.");
    }

    [Fact]
    public void ReleaseRoute_NamesTheArchivesTheReleaseShips()
    {
        const string file = UserGuide;
        const string Version = "v<version>";
        var shipped = ReleaseAssets(Version).Select(a => a[..a.IndexOf(Version, StringComparison.Ordinal)] + Version + "-<rid>").Distinct().ToList();

        Regex.Matches(Read(file), "`(?<name>agentworkflow-[^`]+)`").Select(m => m.Groups["name"].Value).Distinct()
            .ShouldBe(shipped, ignoreOrder: true);
    }

    // Without the SDK, plain `aw setup` writes a `dotnet` entry; and a release pushes packages only when a feed is configured.
    [Fact]
    public void ReleaseRoute_NeedsNeitherAPublishedPackageNorTheSdkUnsaid()
    {
        Read(UserGuide).ShouldContain("aw setup --Run:Server:Command <full path of AgentWorkflow.Mcp>");
        Read(GettingStarted).ShouldContain($"once the packages are on nuget.org: `dotnet tool install --global {CliPackage} --prerelease`");
    }

    private static JsonObject Entry(string file) =>
        JsonNode.Parse(Blocks(Read(file), "json").Single(b => b.Contains("mcpServers", StringComparison.Ordinal)))!["mcpServers"]!["workflow"]!.AsObject();

    private static List<string> Args(JsonNode entry) => [.. entry["args"]!.AsArray().Select(a => a!.GetValue<string>())];

    private static string[] ReleaseAssets(string version)
    {
        var info = new ProcessStartInfo(RuntimeIdentifiersTests.Bash()) { RedirectStandardOutput = true, WorkingDirectory = SourceTree.Root };
        info.ArgumentList.Add("scripts/release-assets.sh");
        info.Environment["VERSION"] = version;

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.ShouldBe(0);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private (string Dir, JsonObject Servers) Setup(params string[] options)
    {
        var project = Directory.CreateDirectory(Path.Combine(_temp, "project")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(_temp, "bin")).FullName;
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "aw.exe" : "aw"), "");
        var stderr = new StringWriter();

        var exit = SetupCommand.Run(["--client", "claude", "--dir", project, "--keys-dir", Path.Combine(_temp, "keys"), .. options],
            new EmbeddedSetupAssets(), ClientProfile.Embedded(), new StringWriter(), stderr, null, bin, passphrase: new FixedPassphrase());

        exit.ShouldBe(0, stderr.ToString());
        return (project, JsonNode.Parse(File.ReadAllText(Path.Combine(project, ".mcp.json")))!["mcpServers"]!.AsObject());
    }

    private sealed class FixedPassphrase : IPassphraseSource
    {
        public Outcome<char[]> Read(string prompt) => Outcome.Ok("unit-test passphrase".ToCharArray());
    }
}
