using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Json.Schema;
using Shouldly;

namespace AgentWorkflow.Tests.Samples;

// The dogfood build guide runs as written: every command names the build workflow, the key pair matches the launcher settings, no unused credential step.
public class DogfoodBuildGuideTests
{
    private const string BuildWorkflow = "--Identity:Workflow build";
    private const string EnvFile = "--env-file .agentworkflow/build.env";

    private static readonly string Guide = File.ReadAllText(Path.Combine(SourceTree.Root, "docs", "dogfood-build.md")).ReplaceLineEndings("\n");

    private static IEnumerable<string> Blocks(string lang) =>
        Regex.Matches(Guide, $"```{lang}\\n(.*?)```", RegexOptions.Singleline).Select(m => m.Groups[1].Value);

    private static string[] ShLines() => [.. Blocks("sh").SelectMany(b => b.Split('\n')).Select(l => l.Trim()).Where(l => l.Length > 0)];

    private static string[] AwLines() => [.. ShLines().Where(l => l.StartsWith("aw ", StringComparison.Ordinal))];

    private static string[] Lines(string verb) => [.. AwLines().Where(l => l.StartsWith($"aw {verb} ", StringComparison.Ordinal))];

    private static string EnvValue(string key) =>
        File.ReadAllLines(Path.Combine(SourceTree.Root, "samples", "run", "build.env.example"))
            .Single(l => l.StartsWith($"{key}=", StringComparison.Ordinal))[(key.Length + 1)..];

    private static bool Valid(string schemaFile, string json)
    {
        var schema = JsonSchema.FromText(File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "schemas", schemaFile)));
        using var doc = JsonDocument.Parse(json);
        return schema.Evaluate(doc.RootElement).IsValid;
    }

    private static IEnumerable<string> JsonBlocks() => Blocks("json");

    // TC1
    [Fact]
    public void Create_commands_name_the_build_workflow()
    {
        var create = Lines("create");

        create.ShouldNotBeEmpty();
        foreach (var line in create)
        {
            line.ShouldContain(BuildWorkflow);
            line.ShouldContain(EnvFile);
        }
    }

    // TC2
    [Fact]
    public void Split_commands_name_the_build_workflow()
    {
        var submit = Lines("submit");

        submit.ShouldNotBeEmpty();
        foreach (var line in submit)
        {
            line.ShouldContain(BuildWorkflow);
            line.ShouldContain("--trigger sliced");
        }
    }

    // TC3: a new verb must be reviewed for the workflow default (`default` unless named).
    [Fact]
    public void Every_aw_command_names_the_build_workflow()
    {
        var lines = AwLines();

        lines.ShouldNotBeEmpty();
        foreach (var line in lines)
        {
            var verb = line.Split(' ')[1];
            verb.ShouldBeOneOf(["create", "submit", "run"], $"unreviewed verb in: {line}");
            line.ShouldContain(verb == "run" ? "--workflow build" : BuildWorkflow, customMessage: line);
        }
    }

    // TC4
    [Fact]
    public void Story_examples_are_valid_create_output_and_the_unchained_one_has_no_depends_on()
    {
        var stories = JsonBlocks().Where(b => b.Contains("\"criteria\"") && !b.Contains("\"items\"")).ToArray();

        stories.Length.ShouldBeGreaterThanOrEqualTo(1);
        foreach (var story in stories)
        {
            Valid("build-create.json", story).ShouldBeTrue(story);
        }

        stories.Count(s => !s.Contains("\"depends-on\"")).ShouldBeGreaterThanOrEqualTo(1, "an unchained story example");
        stories[0].ShouldNotContain("\"depends-on\"");
    }

    // TC5
    [Fact]
    public void Slices_example_is_valid_slices_output()
    {
        var slices = JsonBlocks().Where(b => b.Contains("\"items\"")).ToArray();

        slices.Length.ShouldBeGreaterThanOrEqualTo(1);
        foreach (var block in slices)
        {
            Valid("build-slices.json", block).ShouldBeTrue(block);
        }
    }

    // TC6
    [Fact]
    public void Key_pair_command_writes_the_private_key_path_the_settings_name()
    {
        var privatePath = EnvValue("Session__PrivateKeyPath");
        var line = ShLines().Single(l => l.StartsWith("openssl genpkey", StringComparison.Ordinal));

        line.ShouldContain("-algorithm EC");
        line.ShouldContain("ec_paramgen_curve:P-256");
        line.ShouldContain("-aes-256-cbc");
        line.ShouldContain($"-out {privatePath}");
    }

    // TC7
    [Fact]
    public void Public_key_is_derived_to_the_public_path_and_no_other_pem_path_appears()
    {
        var privatePath = EnvValue("Session__PrivateKeyPath");
        var publicPath = EnvValue("Session__PublicKeyPath");
        var line = ShLines().Single(l => l.StartsWith("openssl pkey", StringComparison.Ordinal));

        line.ShouldContain($"-in {privatePath}");
        line.ShouldContain("-pubout");
        line.ShouldContain($"-out {publicPath}");
        var pems = Regex.Matches(Guide, @"\S+\.pem").Select(m => m.Value.Trim('`', '.', ',', ':')).Distinct().Order();
        pems.ShouldBe(new[] { privatePath, publicPath }.Order());
    }

    // TC8
    [Theory]
    [InlineData("mint-token")]
    [InlineData("--actor")]
    [InlineData("Identity:Credential")]
    [InlineData("Identity__Credential")]
    public void No_credential_step_the_commands_do_not_use(string phrase) => Guide.ShouldNotContain(phrase);

    // TC9 (extra: a mint step coming back under a new verb)
    [Fact]
    public void Commands_hand_the_reader_no_token()
    {
        foreach (var line in ShLines())
        {
            line.ShouldNotContain("token", Case.Insensitive, line);
        }
    }

    // TC10
    [Fact]
    public void Passphrase_prompts_and_openssl_prerequisite_are_stated()
    {
        Guide.ShouldContain("`openssl genpkey` prompts for a passphrase");
        Guide.ShouldContain("Each `aw` command prompts for the key passphrase");
        Guide.ShouldContain("Git Bash");
        Guide.ShouldContain("chmod 600");
    }

    // TC11 (extra)
    [Fact]
    public void Prerequisite_names_aw_on_path_and_links_dev_setup_before_the_first_command()
    {
        var firstCommand = Guide.IndexOf("```sh", StringComparison.Ordinal);

        Guide.IndexOf("dev-setup.md", StringComparison.Ordinal).ShouldBeInRange(0, firstCommand);
        Guide.IndexOf("`aw` on your `PATH`", StringComparison.Ordinal).ShouldBeInRange(0, firstCommand);
    }

    // TC13
    [Theory]
    [InlineData("vault note")]
    [InlineData("vault id")]
    [InlineData("caveman")]
    public void Guide_has_no_private_practice_text(string phrase) => Guide.ShouldNotContain(phrase, Case.Insensitive);

    // TC13 boundary: the product setting stays and the guard phrases do not match it.
    [Fact]
    public void Product_vault_setting_stays_and_is_not_a_private_practice_hit()
    {
        Guide.ShouldContain("Store__Obsidian__Vault");
        foreach (var phrase in new[] { "vault note", "vault id", "caveman" })
        {
            "Store__Obsidian__Vault".ShouldNotContain(phrase, Case.Insensitive);
        }
    }

    // TC14: no plugin copy of the guide, or one equal to it.
    [Fact]
    public void Plugin_copy_of_the_guide_is_absent_or_identical()
    {
        var pluginDocs = Path.Combine(SourceTree.Root, "samples", "claude-code", "plugin", "docs");
        var copies = Directory.Exists(pluginDocs) ? Directory.GetFiles(pluginDocs, "dogfood-build.md", SearchOption.AllDirectories) : [];

        foreach (var copy in copies)
        {
            SameText(File.ReadAllText(copy), Guide).ShouldBeTrue(copy);
        }
    }

    // TC14 extra: the compare fails on a differing copy.
    [Fact]
    public void A_differing_copy_fails_the_compare()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dogfood-guide-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var copy = Path.Combine(dir, "dogfood-build.md");
            File.WriteAllText(copy, Guide + "extra line\n");
            SameText(File.ReadAllText(copy), Guide).ShouldBeFalse();
            File.WriteAllText(copy, Guide.ReplaceLineEndings("\r\n"));
            SameText(File.ReadAllText(copy), Guide).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static bool SameText(string a, string b) => a.ReplaceLineEndings("\n") == b.ReplaceLineEndings("\n");
}
