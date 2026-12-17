using AgentWorkflow.Mcp.Composition;
using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Tests;
using AgentWorkflow.Stores.FileSystem;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using AgentWorkflow.Cli;
using AgentWorkflow.Tests.Architecture;
using Shouldly;
using AgentWorkflow.Application.Security;

namespace AgentWorkflow.Tests.Cli;

// setup: one command writes server config, secrets, agent block, docs and skills for each AI tool; re-runs merge, never clobber.
public sealed class SetupCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aw-setup").FullName;

    // Stands in for ~/.agentworkflow/keys: outside the project, never the real profile.
    private readonly string _keys = Directory.CreateTempSubdirectory("aw-setup-keys").FullName;

    // Stands in for a PATH folder holding the aw command; setup is given this instead of the real PATH.
    private readonly string _bin = MakeBin();

    private static string MakeBin()
    {
        var bin = Directory.CreateTempSubdirectory("aw-setup-bin").FullName;
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "aw.exe" : "aw"), "");
        return bin;
    }

    public void Dispose()
    {
        Directory.Delete(_dir, recursive: true);
        Directory.Delete(_keys, recursive: true);
        Directory.Delete(_bin, recursive: true);
    }

    [Fact]
    public void Setup_refuses_and_writes_nothing_when_aw_is_not_on_PATH()
    {
        var empty = Directory.CreateTempSubdirectory("aw-setup-nopath").FullName;
        try
        {
            var stderr = new StringWriter();

            var exit = SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", _keys], new FakeAssets(), ClientProfile.Embedded(), new StringWriter(), stderr, null, empty, passphrase: new FixedPassphrase());

            exit.ShouldBe(1);
            stderr.ToString().ShouldContain("`aw` is not on PATH");
            stderr.ToString().ShouldContain("dotnet tool install --global AgentWorkflow.Cli");
            Directory.GetFileSystemEntries(_dir).ShouldBeEmpty();
            Directory.GetFileSystemEntries(_keys).ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    [Fact]
    public void Setup_proceeds_when_aw_is_in_a_PATH_folder()
    {
        var exit = SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", _keys], new FakeAssets(), ClientProfile.Embedded(), new StringWriter(), new StringWriter(), null, _bin, passphrase: new FixedPassphrase());

        exit.ShouldBe(0);
        File.Exists(Path.Combine(_dir, ".agentworkflow", "local.env")).ShouldBeTrue();
    }

    [Fact]
    public void A_command_with_another_name_in_the_PATH_folder_does_not_count()
    {
        File.Move(Directory.GetFiles(_bin).Single(), Path.Combine(_bin, OperatingSystem.IsWindows() ? "awx.exe" : "awx"));

        SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", _keys], new FakeAssets(), ClientProfile.Embedded(), new StringWriter(), new StringWriter(), null, _bin, passphrase: new FixedPassphrase()).ShouldBe(1);
    }

    // The sample hook entries run the command by the name setup checks for.
    [Fact]
    public void The_sample_hook_entries_run_the_command_name_setup_checks()
    {
        var hooks = JsonNode.Parse(File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "claude-code", "settings.json")))!["hooks"]!.AsObject();

        var commands = hooks.SelectMany(h => h.Value!.AsArray()).SelectMany(m => m!["hooks"]!.AsArray()).Select(c => c!["command"]!.GetValue<string>()).ToList();

        // The scope entry resolves the name in the hook shell; the advisory entry runs it directly.
        ScopeHook.ShellNames[0].ShouldBe(SetupCommand.CliCommand);
        var scope = commands.Where(ScopeHook.IsScopeHook).ShouldHaveSingleItem();
        scope.ShouldStartWith($"aw_bin=$({string.Join(" || ", ScopeHook.ShellNames.Select(n => $"command -v {n}"))})");
        commands.Except([scope]).ShouldHaveSingleItem().ShouldStartWith($"{SetupCommand.CliCommand} hook ");
    }

    [Theory]
    [InlineData(new[] { "setup" }, true)]
    [InlineData(new[] { "validate-workflow" }, false)]
    [InlineData(new string[] { }, false)]
    public void Matches_only_the_setup_verb(string[] args, bool expected) => SetupCommand.Matches(args).ShouldBe(expected);

    [Fact]
    public void Claude_permissions_deny_the_key_and_minting_without_losing_existing_rules()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".claude"));
        File.WriteAllText(Path.Combine(_dir, ".claude", "settings.json"), """{"permissions":{"allow":["Bash(ls)"],"deny":["Bash(rm *)"]}}""");
        var (exit, _, stderr) = Claude("--store", "obsidian", "--obsidian-key", "k1");
        var (again, _, _) = Claude("--store", "obsidian", "--obsidian-key", "k1");

        exit.ShouldBe(0, stderr);
        again.ShouldBe(0);
        var permissions = Json(Path.Combine(".claude", "settings.json"))["permissions"]!;
        permissions["allow"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe(["Bash(ls)"]);
        var deny = permissions["deny"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        var keys = deny.Single(r => r.StartsWith("Read("))["Read(".Length..^"/**)".Length];
        keys.ShouldEndWith(Path.GetFileName(_keys));
        deny.ShouldBe(
        [
            "Bash(rm *)",
            $"Read({keys}/**)",
            $"Edit({keys}/**)",
            "Bash(*.agentworkflow*keys*)",
            "Bash(*mint-token*)",
            "Bash(aw mint*)",
            $"Bash(*{SetupCommand.PackageName}*mint*)",
        ]);
    }

    [Fact]
    public void Writes_every_agent_file_and_wires_the_server()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "wf"));
        File.WriteAllText(Path.Combine(_dir, "wf", "a.workflow.yaml"), "id: a");
        var (exit, _, stderr) = Claude("--store", "obsidian", "--workflow", "wf/a.workflow.yaml");

        exit.ShouldBe(0, stderr);
        File.ReadAllText(Path.Combine(_dir, ".claude", "agentworkflow.md")).ShouldBe("BLOCK");
        File.ReadAllText(Path.Combine(_dir, ".claude", "agentworkflow", "docs", "guide.md")).ShouldBe("GUIDE");
        File.ReadAllText(Path.Combine(_dir, ".claude", "skills", "author-workflow", "SKILL.md")).ShouldBe("read .claude/agentworkflow/docs/guide.md");
        File.ReadAllText(Path.Combine(_dir, "CLAUDE.md")).ShouldContain("@.claude/agentworkflow.md");

        var server = Json(".mcp.json")["mcpServers"]!["workflow"]!;
        server["command"]!.GetValue<string>().ShouldBe("dotnet");
        server["env"].ShouldBeNull();
        server["args"]!.AsArray().Select(a => a!.GetValue<string>()).TakeLast(3).ShouldBe(["--", "--env-file", Path.Combine(_dir, ".agentworkflow", "local.env")]);
        File.Exists(Path.Combine(_dir, ".claude", "settings.local.json")).ShouldBeFalse();

        var env = LocalEnv();
        env["Store__Obsidian__Command"].ShouldBe("obsidian");
        env["Store__Obsidian__Folder"].ShouldNotBeNullOrWhiteSpace();
        env["Engine__PlanLogPath"].ShouldNotBeNullOrWhiteSpace();
        env["Workflows__default__Path"].ShouldBe(Path.Combine(_dir, "wf", "a.workflow.yaml"));
    }

    [Fact]
    public void Generates_an_es256_key_pair_outside_the_project_and_writes_only_its_paths()
    {
        var (exit, stdout, stderr) = Claude();

        exit.ShouldBe(0, stderr);
        var env = LocalEnv();
        var publicKey = env["Session__PublicKeyPath"]!;
        var privateKey = PrivateKey();
        env.ShouldNotContainKey("Session__PrivateKeyPath");
        Path.GetDirectoryName(publicKey).ShouldBe(_keys);
        Path.GetFileName(publicKey).ShouldBe(Path.GetFileName(_dir).ToLowerInvariant() + ".public.pem");
        Path.GetFileName(privateKey).ShouldBe(Path.GetFileName(_dir).ToLowerInvariant() + ".private.pem");
        File.ReadAllText(privateKey).ShouldStartWith("-----BEGIN ENCRYPTED PRIVATE KEY-----");
        File.ReadAllText(publicKey).ShouldStartWith("-----BEGIN PUBLIC KEY-----");
        Path.GetRelativePath(_dir, privateKey).ShouldStartWith("..");
        var envText = File.ReadAllText(Path.Combine(_dir, ".agentworkflow", "local.env"));
        envText.ShouldNotContain("BEGIN");
        stdout.ShouldNotContain("BEGIN");
    }

    [Fact]
    public void The_private_key_is_readable_only_by_the_user()
    {
        Claude();
        var privateKey = PrivateKey();

        if (OperatingSystem.IsWindows())
        {
            var acl = new FileInfo(privateKey).GetAccessControl();
            acl.AreAccessRulesProtected.ShouldBeTrue();
            Identities(acl).ShouldBe([WindowsIdentity.GetCurrent().User!]);
        }
        else
        {
            File.GetUnixFileMode(privateKey).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<IdentityReference> Identities(FileSecurity acl) =>
        [.. acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule => rule.IdentityReference).Distinct()];

    [Fact]
    public void Rerun_keeps_the_key_pair()
    {
        Claude();
        var privateKey = File.ReadAllText(PrivateKey());

        var (exit, _, stderr) = Claude();

        exit.ShouldBe(0, stderr);
        File.ReadAllText(PrivateKey()).ShouldBe(privateKey);
    }

    [Fact]
    public void Key_name_option_names_the_key_files_and_a_rerun_keeps_the_name()
    {
        Claude("--key-name", "team-alpha");
        Path.GetFileName(LocalEnv()["Session__PublicKeyPath"]!).ShouldBe("team-alpha.public.pem");

        Claude();

        Path.GetFileName(LocalEnv()["Session__PublicKeyPath"]!).ShouldBe("team-alpha.public.pem");
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a\b")]
    [InlineData(@"a\b")]
    [InlineData("..")]
    [InlineData("C:evil")]
    public void A_key_name_that_is_not_a_plain_file_name_is_refused_and_nothing_is_written(string name)
    {
        var (exit, _, stderr) = Claude("--key-name", name);

        exit.ShouldBe(1);
        stderr.ShouldContain("--key-name");
        stderr.ShouldContain("plain file name");
        Directory.GetFiles(_keys).ShouldBeEmpty();
        File.Exists(Path.Combine(_dir, ".agentworkflow", "local.env")).ShouldBeFalse();
    }

    [Fact]
    public void A_kept_name_is_used_as_recorded_not_slugged_again()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".agentworkflow"));
        File.WriteAllText(Path.Combine(_dir, ".agentworkflow", "local.env"), $"Session__PublicKeyPath={Path.Combine(_keys, "Old_Name.v2.public.pem")}\n");

        var (exit, _, stderr) = Claude();

        exit.ShouldBe(0, stderr);
        Path.GetFileName(LocalEnv()["Session__PublicKeyPath"]!).ShouldBe("Old_Name.v2.public.pem");
        stderr.ShouldNotContain("already existed");
    }

    [Fact]
    public void A_name_derived_from_the_folder_that_meets_an_existing_key_warns_of_the_collision()
    {
        Claude();
        File.Delete(Path.Combine(_dir, ".agentworkflow", "local.env"));

        var (exit, _, stderr) = Claude();

        exit.ShouldBe(0, stderr);
        stderr.ShouldContain("WARNING");
        stderr.ShouldContain("--key-name");
    }

    [Fact]
    public void A_rerun_warns_on_stderr_when_others_can_read_the_private_key()
    {
        Claude();
        var privateKey = PrivateKey();
        Widen(privateKey);

        var (exit, _, stderr) = Claude();

        exit.ShouldBe(0, stderr);
        stderr.ShouldContain("WARNING");
        stderr.ShouldContain(privateKey);
    }

    private static void Widen(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(path);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Read, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
    }

    private string PrivateKey() => LocalEnv()["Session__PublicKeyPath"]!.Replace(".public.pem", ".private.pem", StringComparison.Ordinal);

    [Fact]
    public void Keys_inside_the_project_are_refused()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", Path.Combine(_dir, "keys")], new FakeAssets(), ClientProfile.Embedded(), stdout, stderr, null, _bin, passphrase: new FixedPassphrase());

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("--keys-dir");
        Directory.Exists(Path.Combine(_dir, "keys")).ShouldBeFalse();
        File.Exists(Path.Combine(_dir, ".agentworkflow", "local.env")).ShouldBeFalse();
    }

    [Fact]
    public void Keys_default_to_the_user_profile() =>
        SigningKeys.DefaultKeysDir.ShouldBe(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agentworkflow", "keys"));

    [Fact]
    public void Rerun_keeps_settings_and_other_servers_and_does_not_duplicate_the_import()
    {
        File.WriteAllText(Path.Combine(_dir, ".mcp.json"), """{"mcpServers":{"other":{"command":"x"}}}""");
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "# mine\n");
        Claude("--store", "obsidian");
        var publicKey = LocalEnv()["Session__PublicKeyPath"];

        var (exit, _, _) = Claude("--store", "obsidian");

        exit.ShouldBe(0);
        LocalEnv()["Session__PublicKeyPath"].ShouldBe(publicKey);
        LocalEnv()["Store__Obsidian__Command"].ShouldBe("obsidian");
        Json(".mcp.json")["mcpServers"]!["other"].ShouldNotBeNull();
        Json(".mcp.json")["mcpServers"]!["workflow"].ShouldNotBeNull();
        var claude = File.ReadAllText(Path.Combine(_dir, "CLAUDE.md"));
        claude.ShouldStartWith("# mine");
        claude.Split("@.claude/agentworkflow.md").Length.ShouldBe(2);
    }

    [Fact]
    public void Source_adds_add_source_to_server_args()
    {
        Claude("--store", "obsidian", "--source", "/feed");

        Json(".mcp.json")["mcpServers"]!["workflow"]!["args"]!.AsArray().Select(a => a!.GetValue<string>())
            .Take(6).ShouldBe(["dnx", "AgentWorkflow.Mcp", "--prerelease", "--add-source", "/feed", "--yes"]);
    }

    [Fact]
    public void Run_server_override_replaces_the_dnx_launch_in_server_entries()
    {
        Claude("--store", "obsidian", "--Run:Server:Command", "AgentWorkflow.Mcp", "--Run:Server:Args:0", "--quiet", "--source", "/feed");

        var entry = Json(".mcp.json")["mcpServers"]!["workflow"]!;
        entry["command"]!.GetValue<string>().ShouldBe("AgentWorkflow.Mcp");
        entry["args"]!.AsArray().Select(a => a!.GetValue<string>()).Take(2).ShouldBe(["--quiet", "--env-file"]);
    }

    [Fact]
    public void Server_entries_launch_the_mcp_package_through_dnx()
    {
        var (exit, _, stderr) = Run("--client", "claude", "--store", "obsidian");

        exit.ShouldBe(0, stderr);
        var server = Json(".mcp.json")["mcpServers"]!["workflow"]!;
        server["command"]!.GetValue<string>().ShouldBe("dotnet");
        server["args"]!.AsArray().Select(a => a!.GetValue<string>()).Take(5).ShouldBe(["dnx", "AgentWorkflow.Mcp", "--prerelease", "--yes", "--"]);
    }

    [Fact]
    public void Explicit_workflow_that_does_not_exist_fails_and_writes_nothing()
    {
        var (exit, _, stderr) = Run("--store", "obsidian", "--workflow", "nope.workflow.yaml");

        exit.ShouldBe(1);
        stderr.ShouldContain("does not exist");
        Directory.GetFileSystemEntries(_dir).ShouldBeEmpty();
    }

    [Fact]
    public void Defaulted_workflow_that_does_not_exist_warns()
    {
        var (exit, _, stderr) = Run("--store", "obsidian");

        exit.ShouldBe(0);
        stderr.ShouldContain("WARNING");
    }

    [Fact]
    public void Default_store_is_file_needs_no_key_and_creates_the_gitignored_root()
    {
        var (exit, _, stderr) = Claude();

        exit.ShouldBe(0, stderr);
        var root = Path.Combine(_dir, ".agentworkflow", "items");
        Directory.Exists(root).ShouldBeTrue();
        var env = LocalEnv();
        env["Store__Kind"].ShouldBe("file");
        env["Store__File__Root"].ShouldBe(root);
        env.ContainsKey("Store__Obsidian__Command").ShouldBeFalse();
        env.ContainsKey("Commands__Path").ShouldBeFalse();
        File.ReadAllText(Path.Combine(_dir, ".gitignore")).ShouldContain(".agentworkflow/");
    }

    [Fact]
    public void Store_root_override_is_used_and_gitignore_is_not_duplicated()
    {
        var elsewhere = Path.Combine(_dir, "elsewhere");
        File.WriteAllText(Path.Combine(_dir, ".gitignore"), "bin/\n.agentworkflow/\n");

        Claude("--store-root", elsewhere);
        Claude("--store-root", elsewhere);

        LocalEnv()["Store__File__Root"].ShouldBe(elsewhere);
        Directory.Exists(elsewhere).ShouldBeTrue();
        File.ReadAllText(Path.Combine(_dir, ".gitignore")).Split(".agentworkflow/").Length.ShouldBe(2);
    }

    [Fact]
    public void Unknown_store_fails_and_writes_nothing()
    {
        var (exit, _, stderr) = Run("--store", "sqlite");

        exit.ShouldBe(1);
        stderr.ShouldContain("sqlite");
        Directory.GetFileSystemEntries(_dir).ShouldBeEmpty();
    }

    [Fact]
    public void No_tool_detected_writes_the_generic_setup()
    {
        var (exit, stdout, stderr) = Run();

        exit.ShouldBe(0, stderr);
        stdout.ShouldContain("clients: generic (detected");
        var server = Json(".agentworkflow/mcp.json")["mcpServers"]!["workflow"]!;
        server["args"]!.AsArray().Select(a => a!.GetValue<string>()).TakeLast(2).ShouldBe(["--env-file", Path.Combine(_dir, ".agentworkflow", "local.env")]);
        server["env"].ShouldBeNull();
        File.ReadAllText(Path.Combine(_dir, "AGENTS.md")).ShouldContain("<!-- agentworkflow:begin -->\nBLOCK\n<!-- agentworkflow:end -->");
        File.ReadAllText(Path.Combine(_dir, ".agents", "skills", "author-workflow", "SKILL.md")).ShouldBe("read .agents/agentworkflow/docs/guide.md");
        File.ReadAllText(Path.Combine(_dir, ".agents", "agentworkflow", "docs", "guide.md")).ShouldBe("GUIDE");
        File.Exists(Path.Combine(_dir, ".mcp.json")).ShouldBeFalse();
        File.Exists(Path.Combine(_dir, "CLAUDE.md")).ShouldBeFalse();
    }

    [Fact]
    public void Local_env_holds_every_setting_and_is_gitignored()
    {
        var (exit, _, stderr) = Run("--client", "cursor");

        exit.ShouldBe(0, stderr);
        var lines = File.ReadAllLines(Path.Combine(_dir, ".agentworkflow", "local.env"));
        lines.ShouldContain("Store__Kind=file");
        lines.ShouldContain($"Store__File__Root={Path.Combine(_dir, ".agentworkflow", "items")}");
        File.ReadAllText(Path.Combine(_dir, ".gitignore")).ShouldContain(".agentworkflow/");
    }

    [Fact]
    public void Vscode_and_cursor_use_their_own_config_shape_and_share_agents_md()
    {
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "# mine\n");

        var (exit, _, stderr) = Run("--client", "cursor,vscode");

        exit.ShouldBe(0, stderr);
        var vscode = Json(".vscode/mcp.json")["servers"]!["workflow"]!;
        vscode["type"]!.GetValue<string>().ShouldBe("stdio");
        vscode["args"]!.AsArray().Select(a => a!.GetValue<string>()).TakeLast(2).ShouldBe(["--env-file", "${workspaceFolder}/.agentworkflow/local.env"]);
        var cursor = Json(".cursor/mcp.json")["mcpServers"]!["workflow"]!;
        cursor["type"].ShouldBeNull();
        cursor["args"]!.AsArray().Last()!.GetValue<string>().ShouldBe("${workspaceFolder}/.agentworkflow/local.env");
        var agents = File.ReadAllText(Path.Combine(_dir, "AGENTS.md"));
        agents.ShouldStartWith("# mine");
        agents.Split("agentworkflow:begin").Length.ShouldBe(2);
    }

    [Fact]
    public void Rerun_replaces_the_agents_md_block_in_place()
    {
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "# mine\n\n<!-- agentworkflow:begin -->\nOLD\n<!-- agentworkflow:end -->\n\n# after\n");

        Run("--client", "generic");

        var agents = File.ReadAllText(Path.Combine(_dir, "AGENTS.md"));
        agents.ShouldNotContain("OLD");
        agents.ShouldContain("BLOCK");
        agents.ShouldContain("# after");
    }

    [Fact]
    public void Detects_tools_from_their_folders()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".cursor"));

        var (_, stdout, _) = Run();

        stdout.ShouldContain("clients: cursor (detected");
        File.Exists(Path.Combine(_dir, ".cursor", "mcp.json")).ShouldBeTrue();
        File.Exists(Path.Combine(_dir, ".agentworkflow", "mcp.json")).ShouldBeFalse();
    }

    [Fact]
    public void A_private_key_path_added_to_local_env_is_removed_on_rerun()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".agentworkflow"));
        File.WriteAllText(Path.Combine(_dir, ".agentworkflow", "local.env"), "Session__PrivateKeyPath=/somewhere/default.private.pem\nStore__Obsidian__Command=old-obsidian\n");

        Run("--client", "claude,vscode", "--store", "obsidian");

        var env = LocalEnv();
        env.ShouldNotContainKey("Session__PrivateKeyPath");
        env["Store__Obsidian__Command"].ShouldBe("old-obsidian");
    }

    private void SeedEnv(string text)
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".agentworkflow"));
        File.WriteAllText(Path.Combine(_dir, ".agentworkflow", "local.env"), text);
    }

    [Fact]
    public void Setup_renames_old_underscore_obsidian_keys_and_keeps_their_values()
    {
        SeedEnv("Obsidian__Folder=v\nObsidian__Command=c\n");

        var (exit, stdout, stderr) = Run("--client", "claude", "--store", "obsidian");

        exit.ShouldBe(0, stderr);
        var env = LocalEnv();
        env["Store__Obsidian__Folder"].ShouldBe("v");
        env["Store__Obsidian__Command"].ShouldBe("c");
        env.Keys.ShouldNotContain(k => k.StartsWith("Obsidian__", StringComparison.Ordinal));
        stdout.ShouldContain("Obsidian__Folder");
    }

    [Fact]
    public void Setup_renames_the_colon_form_too()
    {
        SeedEnv("Obsidian:Vault=v\n");

        Run("--client", "claude", "--store", "obsidian");

        var env = LocalEnv();
        env["Store__Obsidian__Vault"].ShouldBe("v");
        env.Keys.ShouldNotContain(k => k.StartsWith("Obsidian", StringComparison.Ordinal));
    }

    [Fact]
    public void When_old_and_new_keys_both_exist_the_new_one_wins_and_the_old_is_removed()
    {
        SeedEnv("Obsidian__Folder=old\nStore__Obsidian__Folder=new\n");

        var (_, stdout, _) = Run("--client", "claude", "--store", "obsidian");

        var env = LocalEnv();
        env["Store__Obsidian__Folder"].ShouldBe("new");
        env.ContainsKey("Obsidian__Folder").ShouldBeFalse();
        stdout.ShouldContain("Obsidian__Folder");
    }

    [Fact]
    public void Migration_is_idempotent_and_leaves_other_keys_alone()
    {
        SeedEnv("Obsidian__Folder=v\nCustom__Thing=keep\n");
        Run("--client", "claude", "--store", "obsidian");
        var first = File.ReadAllText(Path.Combine(_dir, ".agentworkflow", "local.env"));

        var (_, stdout, _) = Run("--client", "claude", "--store", "obsidian");

        File.ReadAllText(Path.Combine(_dir, ".agentworkflow", "local.env")).ShouldBe(first);
        LocalEnv()["Custom__Thing"].ShouldBe("keep");
        stdout.ShouldNotContain("migrated");
    }

    [Fact]
    public void Commands_and_repo_root_land_in_local_env_and_survive_a_rerun()
    {
        var catalog = Path.Combine(_dir, "commands.yaml");
        var repo = Path.Combine(_dir, "repo");

        Claude("--commands", catalog, "--repo-root", repo);
        Claude();

        var env = LocalEnv();
        env["Commands__Path"].ShouldBe(catalog);
        env["Worktree__RepoRoot"].ShouldBe(repo);
    }

    [Fact]
    public void Unknown_client_fails_and_writes_nothing()
    {
        var (exit, _, stderr) = Run("--client", "claude,emacs");

        exit.ShouldBe(1);
        stderr.ShouldContain("emacs");
        Directory.GetFileSystemEntries(_dir).ShouldBeEmpty();
    }

    [Fact]
    public void Every_embedded_profile_has_a_unique_name_and_generic_exists()
    {
        var profiles = ClientProfile.Embedded();

        profiles.Select(p => p.Name).ShouldBeUnique();
        profiles.ShouldContain(p => p.Name == "generic" && p.Detect.Count == 0);
    }

    private Dictionary<string, string?> LocalEnv() => new(AgentWorkflow.Application.EnvFile.Read(Path.Combine(_dir, ".agentworkflow", "local.env")));

    private JsonNode Json(string path) => JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, path)))!;

    [Fact]
    public void Vscode_gets_a_dashboard_task_that_keeps_the_users_other_tasks()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".vscode"));
        File.WriteAllText(Path.Combine(_dir, ".vscode", "tasks.json"), """{"version":"2.0.0","tasks":[{"label":"build"}]}""");

        Run("--client", "vscode");
        Run("--client", "vscode");

        var tasks = Json(".vscode/tasks.json")["tasks"]!.AsArray();
        tasks.Select(t => t!["label"]!.GetValue<string>()).ShouldBe(["build", "Workflow dashboard"]);
        tasks[1]!["command"]!.GetValue<string>().ShouldBe("aw");
        var args = tasks[1]!["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        args.First().ShouldBe("dashboard");
        args.ShouldContain("${workspaceFolder}/.agentworkflow/local.env");
    }

    [Fact]
    public void Other_tools_get_no_tasks_file()
    {
        Run("--client", "cursor");

        File.Exists(Path.Combine(_dir, ".vscode", "tasks.json")).ShouldBeFalse();
    }

    private const string UnsetWorkflow = "types:\n  story:\n    root: {id-width: 3}\n    # root: {id-prefix: OLD-}\n  change:\n    root: {id-prefix: \"\", id-width: 3}\n";

    private string WriteWorkflow(string yaml)
    {
        var path = Path.Combine(_dir, "workflows", "default.workflow.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, yaml);
        return path;
    }

    private (int Exit, string Out, string Err) RunWithInput(string? input, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = SetupCommand.Run(["--client", "claude", .. args, "--dir", _dir, "--keys-dir", _keys], new FakeAssets(), ClientProfile.Embedded(), stdout, stderr, input is null ? null : new StringReader(input), _bin, passphrase: new FixedPassphrase());
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void A_prefix_already_in_the_workflow_is_reported_not_asked()
    {
        var path = WriteWorkflow("types:\n  story:\n    root: {id-prefix: US-, id-width: 3}\n");

        var (exit, stdout, stderr) = RunWithInput("OTHER\n");

        exit.ShouldBe(0, stderr);
        stdout.ShouldContain($"ID prefix: US- (from {path})");
        stdout.ShouldNotContain("Work-item ID prefix for this project");
        File.ReadAllText(path).ShouldNotContain("OTHER");
    }

    [Fact]
    public void An_unset_prefix_is_asked_and_written_to_every_root_without_one()
    {
        var path = WriteWorkflow(UnsetWorkflow);

        var (exit, stdout, stderr) = RunWithInput("PROJ\n");

        exit.ShouldBe(0, stderr);
        stdout.ShouldContain("Work-item ID prefix for this project");
        stdout.ShouldContain($"ID prefix: PROJ- (written to {path})");
        var text = File.ReadAllText(path);
        text.ShouldContain("  story:\n    root: {id-prefix: PROJ-, id-width: 3}\n");
        text.ShouldContain("  change:\n    root: {id-prefix: PROJ-, id-width: 3}\n");
        text.ShouldContain("# root: {id-prefix: OLD-}");
        IdPrefix.Read(text).Unset.ShouldBe(0);
    }

    [Fact]
    public void The_flag_skips_the_prompt()
    {
        var path = WriteWorkflow(UnsetWorkflow);

        var (exit, stdout, stderr) = RunWithInput("ignored\n", "--id-prefix", "ACME");

        exit.ShouldBe(0, stderr);
        stdout.ShouldNotContain("Work-item ID prefix for this project");
        File.ReadAllText(path).ShouldContain("id-prefix: ACME-");
    }

    [Fact]
    public void Without_a_terminal_and_without_the_flag_nothing_changes()
    {
        var path = WriteWorkflow(UnsetWorkflow);

        var (exit, stdout, stderr) = RunWithInput(null);

        exit.ShouldBe(0, stderr);
        stdout.ShouldContain("ID prefix: not set in");
        stdout.ShouldContain("--id-prefix <P>");
        File.ReadAllText(path).ShouldBe(UnsetWorkflow);
    }

    [Fact]
    public void A_blank_answer_changes_nothing()
    {
        var path = WriteWorkflow(UnsetWorkflow);

        var (exit, stdout, _) = RunWithInput("\n");

        exit.ShouldBe(0);
        stdout.ShouldContain("ID prefix: not set in");
        File.ReadAllText(path).ShouldBe(UnsetWorkflow);
    }

    [Fact]
    public void With_no_workflow_setup_says_the_prefix_is_asked_later_and_creates_none()
    {
        var (exit, stdout, stderr) = RunWithInput("PROJ\n", "--id-prefix", "PROJ");

        exit.ShouldBe(0, stderr);
        stdout.ShouldContain("setup asks for it once a workflow exists");
        File.Exists(Path.Combine(_dir, "workflows", "default.workflow.yaml")).ShouldBeFalse();
    }

    [Theory]
    [InlineData("1abc")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("")]
    public void An_invalid_flag_value_fails_and_writes_nothing(string prefix)
    {
        var path = WriteWorkflow(UnsetWorkflow);

        var (exit, _, stderr) = RunWithInput(null, "--id-prefix", prefix);

        exit.ShouldBe(1);
        stderr.ShouldContain("not a valid ID prefix");
        File.ReadAllText(path).ShouldBe(UnsetWorkflow);
        File.Exists(Path.Combine(_dir, ".agentworkflow", "local.env")).ShouldBeFalse();
    }

    [Fact]
    public void An_invalid_answer_fails_and_writes_nothing()
    {
        var path = WriteWorkflow(UnsetWorkflow);

        var (exit, _, stderr) = RunWithInput("9bad\n");

        exit.ShouldBe(1);
        stderr.ShouldContain("not a valid ID prefix");
        File.ReadAllText(path).ShouldBe(UnsetWorkflow);
    }

    [Fact]
    public void Rerunning_after_the_prefix_is_written_reports_it()
    {
        WriteWorkflow(UnsetWorkflow);
        RunWithInput("PROJ\n");

        var (_, stdout, _) = RunWithInput("PROJ\n");

        stdout.ShouldContain("ID prefix: PROJ-");
        stdout.ShouldNotContain("Work-item ID prefix for this project");
    }

    // Every guide the shipped block links must be written where the block's rewritten link points, and the guides' own relative links must resolve.
    [Fact]
    public void The_shipped_block_links_resolve_to_guides_setup_wrote()
    {
        var stdout = new StringWriter();
        var exit = SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", _keys], new EmbeddedSetupAssets(), ClientProfile.Embedded(), stdout, new StringWriter(), null, _bin, passphrase: new FixedPassphrase());
        exit.ShouldBe(0, stdout.ToString());

        var block = File.ReadAllText(Path.Combine(_dir, ".claude", "agentworkflow.md"));
        var links = System.Text.RegularExpressions.Regex.Matches(block, @"\]\((?<p>[^)#]+\.md)\)").Select(m => m.Groups["p"].Value).ToList();
        links.Count.ShouldBeGreaterThan(0);
        foreach (var link in links)
        {
            File.Exists(Path.Combine(_dir, link.Replace('/', Path.DirectorySeparatorChar))).ShouldBeTrue($"block links {link}, setup did not write it");
        }

        var guides = Directory.GetFiles(Path.Combine(_dir, ".claude", "agentworkflow", "docs", "agents"), "*.md");
        guides.ShouldNotBeEmpty();
        foreach (var guide in guides)
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(guide), @"\]\((?<p>[^)#:]+\.md)\)"))
            {
                File.Exists(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(guide)!, m.Groups["p"].Value))).ShouldBeTrue($"{Path.GetFileName(guide)} links {m.Groups["p"].Value}");
            }
        }
    }

    // ---- presets: a fresh setup writes a working workflow and never overwrites a user's file ----

    private static string Samples => Path.Combine(SourceTree.Root, "samples");

    private (int Exit, string Out, string Err) Preset(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = SetupCommand.Run(["--client", "claude", .. args, "--dir", _dir, "--keys-dir", _keys], new EmbeddedSetupAssets(), ClientProfile.Embedded(), stdout, stderr, null, _bin, passphrase: new FixedPassphrase());
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private string DefaultPath => Path.Combine(_dir, "workflows", "default.workflow.yaml");

    // Every file under the project and the key folder with its bytes, to prove a refusal wrote nothing.
    private Dictionary<string, string> Snapshot() =>
        new[] { _dir, _keys }.SelectMany(root => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            .ToDictionary(f => f, f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))));

    // TC-S1: no flags, no workflow: the first catalog preset (kanban) is written; its root already carries CARD-, so the prefix step reports it.
    [Fact]
    public void Default_setup_with_no_flags_writes_the_kanban_preset_and_its_schema_and_reports_its_prefix()
    {
        var (exit, stdout, stderr) = Preset();

        exit.ShouldBe(0, stderr);
        File.ReadAllText(DefaultPath).ShouldBe(File.ReadAllText(Path.Combine(Samples, "kanban.workflow.yaml")));
        File.ReadAllBytes(Path.Combine(_dir, "workflows", "schemas", "kanban-create.json")).ShouldBe(File.ReadAllBytes(Path.Combine(Samples, "schemas", "kanban-create.json")));
        stdout.ShouldContain($"wrote workflow {DefaultPath} (preset kanban)");
        stdout.ShouldContain($"ID prefix: CARD- (from {DefaultPath})");
        stderr.ShouldNotContain("no workflow");
    }

    // TC-S2
    [Fact]
    public void A_missing_workflow_path_from_local_env_receives_the_kanban_preset()
    {
        var target = Path.Combine(_dir, "elsewhere", "board.workflow.yaml");
        Directory.CreateDirectory(Path.Combine(_dir, ".agentworkflow"));
        File.WriteAllText(Path.Combine(_dir, ".agentworkflow", "local.env"), $"Workflows__default__Path={target}\n");

        var (exit, stdout, stderr) = Preset();

        exit.ShouldBe(0, stderr);
        File.Exists(target).ShouldBeTrue();
        File.Exists(DefaultPath).ShouldBeFalse();
        stdout.ShouldContain($"wrote workflow {target} (preset kanban)");
    }

    // TC-S3
    [Fact]
    public void The_output_after_writing_kanban_lists_its_states_and_roles()
    {
        var (_, stdout, _) = Preset();

        stdout.ShouldContain("  roles: human, agent");
        stdout.ShouldContain("  card states: todo, doing, done");
    }

    // TC-S4
    [Theory]
    [InlineData("kanban")]
    [InlineData("default")]
    public void The_mint_hint_names_the_default_workflow_key_for_every_preset(string preset)
    {
        var (_, stdout, _) = Preset("--preset", preset);

        stdout.ShouldContain("mint-token --env-file .agentworkflow/local.env --workflow default --role <role> --actor <name>");
        LocalEnv()["Workflows__default__Path"].ShouldBe(DefaultPath);
    }

    // TC-S5
    [Fact]
    public void The_default_preset_writes_every_schema_it_references_byte_for_byte()
    {
        var (exit, _, stderr) = Preset("--preset", "default");

        exit.ShouldBe(0, stderr);
        var refs = System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(Samples, "default.workflow.yaml")), @"schema:\s*(schemas/[A-Za-z0-9._-]+\.json)").Select(m => m.Groups[1].Value).Distinct().ToList();
        refs.ShouldNotBeEmpty();
        foreach (var schema in refs)
        {
            File.ReadAllBytes(Path.Combine(_dir, "workflows", schema)).ShouldBe(File.ReadAllBytes(Path.Combine(Samples, schema)), schema);
        }
    }

    // TC-S6: the default preset's roots all carry a prefix, so the written file is the source apart from the root prefixes setup may prepend to (US-147).
    [Fact]
    public void The_default_preset_workflow_equals_its_source_except_root_prefixes_the_prepend_path()
    {
        Preset("--preset", "default").Exit.ShouldBe(0);

        WorkflowMask.Masked(File.ReadAllText(DefaultPath)).ShouldBe(WorkflowMask.Masked(File.ReadAllText(Path.Combine(Samples, "default.workflow.yaml"))));
    }

    // TC-S7
    [Theory]
    [InlineData("types:\n  a:\n    root: {id-prefix: X-}\n    states: {s: {}}\n", "types:\n  a:\n    root: {id-prefix: P-X-}\n    states: {s: {}}\n", true)]
    [InlineData("types:\n  a:\n    root: {id-prefix: X-}\n    states: {s: {}}\n", "types:\n  a:\n    root: {id-prefix: X-}\n    states: {t: {}}\n", false)]
    [InlineData("types:\n  a:\n    root: {id-prefix: X-}\n    other: {id-prefix: Q-}\n", "types:\n  a:\n    root: {id-prefix: X-}\n    other: {id-prefix: R-}\n", false)]
    [InlineData("roles: [a, b]\ntypes:\n  a:\n    root: {id-prefix: X-}\n", "roles: [a, c]\ntypes:\n  a:\n    root: {id-prefix: X-}\n", false)]
    [InlineData("roles: [a, b]\ntypes:\n  a:\n    root: {id-prefix: X-}\n", "roles: [b, a]\ntypes:\n  a:\n    root: {id-prefix: X-}\n", false)]
    [InlineData("types:\n  a:\n    root: {id-prefix: X-}\n", "extra: 1\ntypes:\n  a:\n    root: {id-prefix: X-}\n", false)]
    public void The_prefix_mask_hides_only_root_prefix_values(string original, string changed, bool equal) =>
        (WorkflowMask.Masked(original) == WorkflowMask.Masked(changed)).ShouldBe(equal);

    // TC-S8
    [Fact]
    public void The_server_builds_from_the_written_default_preset()
    {
        Preset("--preset", "default").Exit.ShouldBe(0);
        var catalog = SampleRepo.Catalog(new HostLayout(_dir));
        var store = new FileStateStore(Path.Combine(_dir, "items"));

        var built = EngineWorld.Build(store, store, new FilePlanLog(Path.Combine(_dir, "plans")), DefaultPath, catalog: catalog, workflowId: "default");

        built.IsOk.ShouldBeTrue($"{built.Violation?.Code} {built.Violation?.Message}");
    }

    // TC-S9
    [Fact]
    public void An_unknown_preset_names_itself_lists_the_valid_ones_and_writes_nothing()
    {
        var (exit, _, stderr) = Preset("--preset", "nosuch");

        exit.ShouldBe(1);
        stderr.ShouldContain("'nosuch'");
        stderr.ShouldContain("kanban, default");
        Snapshot().ShouldBeEmpty();
    }

    // TC-S10
    [Theory]
    [InlineData("")]
    [InlineData("KANBAN")]
    [InlineData("../x")]
    [InlineData("kanban/../default")]
    public void A_preset_name_must_match_a_catalog_name_exactly(string name)
    {
        var (exit, _, stderr) = Preset("--preset", name);

        exit.ShouldBe(1);
        stderr.ShouldContain($"unknown preset '{name}'");
        Snapshot().ShouldBeEmpty();
    }

    // TC-S11
    [Theory]
    [InlineData(null)]
    [InlineData("kanban")]
    [InlineData("default")]
    public void An_existing_workflow_and_its_schema_are_kept_whatever_preset_is_asked(string? preset)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "workflows", "schemas"));
        File.WriteAllText(DefaultPath, "id: Mine\nschema: schemas/mine.json\n");
        File.WriteAllText(Path.Combine(_dir, "workflows", "schemas", "mine.json"), "{}");

        var (exit, stdout, stderr) = preset is null ? Preset() : Preset("--preset", preset);

        exit.ShouldBe(0, stderr);
        File.ReadAllText(DefaultPath).ShouldBe("id: Mine\nschema: schemas/mine.json\n");
        File.ReadAllText(Path.Combine(_dir, "workflows", "schemas", "mine.json")).ShouldBe("{}");
        Directory.GetFiles(Path.Combine(_dir, "workflows", "schemas")).Length.ShouldBe(1);
        stdout.ShouldContain($"kept existing workflow {DefaultPath}");
        stdout.ShouldNotContain("wrote workflow");
    }

    // TC-S12
    [Fact]
    public void A_second_run_after_a_preset_write_keeps_the_files()
    {
        Preset("--preset", "default").Exit.ShouldBe(0);
        var before = File.ReadAllBytes(DefaultPath);

        var (exit, stdout, _) = Preset("--preset", "default");

        exit.ShouldBe(0);
        File.ReadAllBytes(DefaultPath).ShouldBe(before);
        stdout.ShouldContain($"kept existing workflow {DefaultPath}");
    }

    // TC-S13
    [Fact]
    public void List_presets_prints_every_catalog_name_and_description_and_writes_nothing()
    {
        var (exit, stdout, _) = Preset("--list-presets");

        exit.ShouldBe(0);
        stdout.ShouldContain("  kanban: Basic kanban board: cards move todo, doing, done.");
        stdout.ShouldContain("  default: Software-design process:");
        Snapshot().ShouldBeEmpty();
    }

    // TC-S14
    [Fact]
    public void A_preset_with_a_missing_workflow_path_is_written_there_with_its_schemas_beside_it()
    {
        var (exit, stdout, stderr) = Preset("--preset", "default", "--workflow", "wf/flow.workflow.yaml");

        exit.ShouldBe(0, stderr);
        File.Exists(Path.Combine(_dir, "wf", "flow.workflow.yaml")).ShouldBeTrue();
        File.Exists(Path.Combine(_dir, "wf", "schemas", "default-create-story.json")).ShouldBeTrue();
        stdout.ShouldContain("(preset default)");
    }

    // TC-S15
    [Fact]
    public void A_missing_explicit_workflow_without_a_preset_still_fails_and_writes_nothing()
    {
        var (exit, _, stderr) = Preset("--workflow", "wf/none.workflow.yaml");

        exit.ShouldBe(1);
        stderr.ShouldContain("does not exist. Nothing written.");
        Snapshot().ShouldBeEmpty();
    }

    // TC-S16
    [Fact]
    public void An_existing_explicit_workflow_without_a_preset_is_kept()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "wf"));
        File.WriteAllText(Path.Combine(_dir, "wf", "a.workflow.yaml"), "id: a");

        var (exit, stdout, _) = Preset("--workflow", "wf/a.workflow.yaml");

        exit.ShouldBe(0);
        File.ReadAllText(Path.Combine(_dir, "wf", "a.workflow.yaml")).ShouldBe("id: a");
        stdout.ShouldContain("kept existing workflow");
    }

    private void Plant(string relative, string content)
    {
        var path = Path.Combine(_dir, "workflows", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    // TC-S17
    [Fact]
    public void A_schema_that_exists_with_other_content_is_a_conflict_and_nothing_is_written()
    {
        Plant("schemas/kanban-create.json", "{\"mine\":true}");
        var before = Snapshot();

        var (exit, _, stderr) = Preset();

        exit.ShouldBe(1);
        stderr.ShouldContain(Path.Combine(_dir, "workflows", "schemas", "kanban-create.json"));
        stderr.ShouldContain("Nothing written.");
        Snapshot().ShouldBe(before);
    }

    // TC-S18
    [Fact]
    public void A_schema_that_exists_with_identical_content_is_kept_and_the_preset_is_written()
    {
        Plant("schemas/kanban-create.json", File.ReadAllText(Path.Combine(Samples, "schemas", "kanban-create.json")));

        var (exit, stdout, stderr) = Preset();

        exit.ShouldBe(0, stderr);
        File.Exists(DefaultPath).ShouldBeTrue();
        stdout.ShouldContain("(preset kanban)");
    }

    // TC-S19, TC-S20: every conflict is listed, and none of the other files, config or keys is written.
    [Fact]
    public void Every_conflicting_schema_is_listed_and_the_run_writes_nothing_before_the_check()
    {
        Plant("schemas/default-create-story.json", "{}");
        Plant("schemas/default-problem.json", "{}");
        var before = Snapshot();

        var (exit, _, stderr) = Preset("--preset", "default");

        exit.ShouldBe(1);
        stderr.ShouldContain("default-create-story.json");
        stderr.ShouldContain("default-problem.json");
        Snapshot().ShouldBe(before);
        File.Exists(DefaultPath).ShouldBeFalse();
        Directory.Exists(Path.Combine(_dir, ".agentworkflow")).ShouldBeFalse();
    }

    // TC-S21
    [Fact]
    public void A_project_folder_with_spaces_and_unicode_receives_the_preset_with_its_schema()
    {
        var spaced = Path.Combine(_dir, "my projet é");
        Directory.CreateDirectory(spaced);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = SetupCommand.Run(["--client", "claude", "--dir", spaced, "--keys-dir", _keys], new EmbeddedSetupAssets(), ClientProfile.Embedded(), stdout, stderr, null, _bin, passphrase: new FixedPassphrase());

        exit.ShouldBe(0, stderr.ToString());
        File.Exists(Path.Combine(spaced, "workflows", "default.workflow.yaml")).ShouldBeTrue();
        File.Exists(Path.Combine(spaced, "workflows", "schemas", "kanban-create.json")).ShouldBeTrue();
    }

    // ---- starter command catalog: written beside a preset workflow unless the project already names its own ----

    private static string Starter => File.ReadAllText(Path.Combine(Samples, "starter.commands.yaml"));

    [Theory]
    [InlineData(new[] { "--preset", "default" }, "workflows")]
    [InlineData(new string[0], "workflows")]
    [InlineData(new[] { "--preset", "default", "--workflow", "wf/flow.workflow.yaml" }, "wf")]
    public void A_preset_setup_writes_the_starter_catalog_beside_the_workflow_and_a_rerun_keeps_it(string[] args, string folder)
    {
        var path = Path.Combine(_dir, folder, "commands.yaml");

        var (exit, stdout, stderr) = Preset(args);

        exit.ShouldBe(0, stderr);
        File.ReadAllText(path).ShouldBe(Starter);
        LocalEnv()["Commands__Path"].ShouldBe(path);
        stdout.ShouldContain($"wrote command catalog {path}");

        var (again, _, rerunError) = Preset(args);

        again.ShouldBe(0, rerunError);
        File.ReadAllText(path).ShouldBe(Starter);
        LocalEnv()["Commands__Path"].ShouldBe(path);
    }

    [Theory]
    [InlineData("--commands")]
    [InlineData("--Commands:Path")]
    [InlineData(null)]
    public void A_catalog_the_project_already_names_wins_over_the_starter(string? flag)
    {
        var mine = Path.Combine(_dir, "mine.yaml");
        if (flag is null)
        {
            SeedEnv($"Commands__Path={mine}\n");
        }

        var (exit, stdout, stderr) = flag is null ? Preset() : Preset(flag, mine);

        exit.ShouldBe(0, stderr);
        File.Exists(Path.Combine(_dir, "workflows", "commands.yaml")).ShouldBeFalse();
        LocalEnv().GetValueOrDefault("Commands__Path").ShouldBe(flag == "--Commands:Path" ? null : mine);
        stdout.ShouldNotContain("command catalog");
    }

    [Fact]
    public void A_different_catalog_beside_the_workflow_is_a_conflict_and_nothing_is_written()
    {
        Plant("commands.yaml", "commands: {}\n");
        var before = Snapshot();

        var (exit, _, stderr) = Preset();

        exit.ShouldBe(1);
        stderr.ShouldContain($"would overwrite existing files with different content: {Path.Combine(_dir, "workflows", "commands.yaml")}");
        stderr.ShouldContain("Nothing written.");
        Snapshot().ShouldBe(before);
    }

    // The workflow text with every root type's id-prefix blanked, rendered as one canonical string; order of keys and list items counts.
    private static class WorkflowMask
    {
        public static string Masked(string yaml)
        {
            var stream = new YamlDotNet.RepresentationModel.YamlStream();
            stream.Load(new StringReader(yaml));
            var root = (YamlDotNet.RepresentationModel.YamlMappingNode)stream.Documents[0].RootNode;
            var types = root.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("types"), out var t) ? t as YamlDotNet.RepresentationModel.YamlMappingNode : null;
            var result = Render(root, types);
            return result;
        }

        private static string Render(YamlDotNet.RepresentationModel.YamlNode node, YamlDotNet.RepresentationModel.YamlMappingNode? types)
        {
            switch (node)
            {
                case YamlDotNet.RepresentationModel.YamlMappingNode map:
                    return "{" + string.Join(",", map.Children.Select(kv => $"{Render(kv.Key, types)}:{Value(map, kv, types)}")) + "}";
                case YamlDotNet.RepresentationModel.YamlSequenceNode seq:
                    return "[" + string.Join(",", seq.Children.Select(c => Render(c, types))) + "]";
                default:
                    return ((YamlDotNet.RepresentationModel.YamlScalarNode)node).Value ?? "";
            }
        }

        // A root's `id-prefix` is the one value hidden: the mapping is the `root` child of one of the root document's `types`.
        private static string Value(YamlDotNet.RepresentationModel.YamlMappingNode owner, KeyValuePair<YamlDotNet.RepresentationModel.YamlNode, YamlDotNet.RepresentationModel.YamlNode> entry, YamlDotNet.RepresentationModel.YamlMappingNode? types)
        {
            var isRootPrefix = types is not null
                && entry.Key is YamlDotNet.RepresentationModel.YamlScalarNode { Value: "id-prefix" }
                && types.Children.Values.OfType<YamlDotNet.RepresentationModel.YamlMappingNode>().Any(type => type.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("root"), out var r) && ReferenceEquals(r, owner));
            return isRootPrefix ? "*" : Render(entry.Value, types);
        }
    }

    private const string OldScopeCommand = "Store__Kind=\"$STORE_KIND\" aw hook pre-tool-use --role \"$AGENT_ROLE\" --actor \"$AGENT_ACTOR\"";

    private static readonly string OldScopeSettings = new JsonObject
    {
        ["model"] = "kept",
        ["permissions"] = new JsonObject { ["deny"] = new JsonArray("Read(mine)") },
        ["hooks"] = new JsonObject
        {
            ["PreToolUse"] = new JsonArray(new JsonObject
            {
                ["matcher"] = "Edit",
                ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = OldScopeCommand, ["timeout"] = 30 }),
            }),
        },
    }.ToJsonString();

    private const string EditGuard = "guards: .claude/settings.json: file-scope hook (PreToolUse matcher 'Edit', fail closed)";

    private string SettingsPath => Path.Combine(_dir, ".claude", "settings.json");

    private void WriteSettings(string text, string name = "settings.json")
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".claude"));
        File.WriteAllText(Path.Combine(_dir, ".claude", name), text);
    }

    private static string[] SettingsLines(string stdout) =>
        [.. stdout.ReplaceLineEndings("\n").Split('\n').Where(l => l.Contains(".claude/settings", StringComparison.Ordinal))];

    [Fact]
    public void Setup_rerun_repairs_fail_open_entry_in_settings_file()
    {
        WriteSettings(OldScopeSettings);

        var (exit, stdout, stderr) = Claude();

        exit.ShouldBe(0, stderr);
        var settings = JsonNode.Parse(File.ReadAllText(SettingsPath))!;
        settings["hooks"]!["PreToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>()
            .ShouldBe(ScopeHook.Command.Replace("\"$aw_bin\"", "Store__Kind=\"$STORE_KIND\" \"$aw_bin\""));
        settings["model"]!.GetValue<string>().ShouldBe("kept");
        var deny = settings["permissions"]!["deny"]!.AsArray().Select(d => d!.GetValue<string>()).ToList();
        deny[0].ShouldBe("Read(mine)");
        deny.Count.ShouldBeGreaterThan(1);
        SettingsLines(stdout).ShouldBe(
            ["wrote .claude/settings.json", ".claude/settings.json: rewrote the file-scope hook (PreToolUse matcher 'Edit') to fail closed", EditGuard]);
    }

    [Fact]
    public void Setup_twice_is_stable()
    {
        WriteSettings(OldScopeSettings);
        Claude().Exit.ShouldBe(0);
        var first = File.ReadAllText(SettingsPath);

        var (exit, stdout, _) = Claude();

        exit.ShouldBe(0);
        File.ReadAllText(SettingsPath).ShouldBe(first);
        SettingsLines(stdout).ShouldBe(["wrote .claude/settings.json", EditGuard]);
    }

    private const string Matcher = "Write|Edit|MultiEdit|NotebookEdit";
    private const string Guard = $"guards: .claude/settings.json: file-scope hook (PreToolUse matcher '{Matcher}', fail closed)";
    private const string Installed = $".claude/settings.json: installed the file-scope hook (PreToolUse matcher '{Matcher}')";

    // The one entry setup adds, as text, so a comparison covers every property of it.
    private string InstalledGroup() => new JsonObject
    {
        ["matcher"] = Matcher,
        ["hooks"] = new JsonArray(new JsonObject
        {
            ["type"] = "command",
            ["command"] = ScopeHook.WithArguments($"--env-file '{Path.Combine(_dir, ".agentworkflow", "local.env").Replace('\\', '/')}'"),
            ["timeout"] = 30,
        }),
    }.ToJsonString();

    private JsonArray PreToolUse() => JsonNode.Parse(File.ReadAllText(SettingsPath))!["hooks"]!["PreToolUse"]!.AsArray();

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"hooks":{"PreToolUse":[]}}""")]
    public void Setup_installs_the_scope_hook_with_the_absolute_env_file(string? before)
    {
        if (before is not null)
        {
            WriteSettings(before);
        }

        var (exit, stdout, stderr) = ClaudeScoped();

        exit.ShouldBe(0, stderr);
        PreToolUse().Select(g => g!.ToJsonString()).ShouldBe([InstalledGroup()]);
        JsonNode.Parse(File.ReadAllText(SettingsPath))!["permissions"]!["deny"]!.AsArray().ShouldNotBeEmpty();
        SettingsLines(stdout).ShouldBe(["wrote .claude/settings.json", Installed, Guard]);
    }

    [Fact]
    public void A_client_without_a_hook_matcher_gets_no_scope_hook()
    {
        var profiles = ClientProfile.Embedded().Select(p => p with { ScopeHookMatcher = null }).ToList();
        var stdout = new StringWriter();

        var exit = SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", _keys, "--workflow", ScopedWorkflow()], new FakeAssets(), profiles, stdout, new StringWriter(), null, _bin, passphrase: new FixedPassphrase());

        exit.ShouldBe(0);
        JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject().Select(p => p.Key).ShouldBe(["permissions"]);
        stdout.ToString().ShouldNotContain("file-scope hook");
        stdout.ToString().ShouldNotContain(ScopeHook.RoleVariable);
    }

    [Fact]
    public void Setup_says_how_role_and_actor_reach_the_hook()
    {
        var (exit, stdout, stderr) = ClaudeScoped();

        exit.ShouldBe(0, stderr);
        stdout.ReplaceLineEndings("\n").Split('\n').Where(l => l.Contains("hook", StringComparison.Ordinal)).ShouldBe(
        [
            Installed,
            Guard,
            "  file-scope hook: it reads AGENT_ROLE and AGENT_ACTOR. `aw run` sets both for each agent; an agent you start by hand needs both set before it starts, or its edits are blocked.",
        ]);
        SetupCommand.Usage.ShouldNotContain("Installs no hooks");
    }

    [Fact]
    public void Setup_keeps_every_other_setting()
    {
        const string Before = """{"model":"m","env":{"A":"1"},"unknown":[1,{"b":null}],"permissions":{"allow":["Bash(ls)"]},"hooks":{"PostToolUse":[{"matcher":"Bash","hooks":[{"type":"command","command":"aw hook post-tool-use"}]}],"PreToolUse":[{"matcher":"Bash","hooks":[{"type":"command","command":"./lint.sh"}]}]}}""";
        WriteSettings(Before);

        var (exit, _, stderr) = ClaudeScoped();

        exit.ShouldBe(0, stderr);
        var after = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        var groups = after["hooks"]!["PreToolUse"]!.AsArray();
        groups.Count.ShouldBe(2);
        groups[1]!.ToJsonString().ShouldBe(InstalledGroup());
        groups.RemoveAt(1);
        after["permissions"]!.AsObject().Remove("deny").ShouldBeTrue();
        JsonNode.DeepEquals(after, JsonNode.Parse(Before)).ShouldBeTrue(after.ToJsonString());
    }

    [Fact]
    public void Setup_rerun_adds_no_second_scope_hook()
    {
        ClaudeScoped().Exit.ShouldBe(0);
        var first = File.ReadAllBytes(SettingsPath);

        var (exit, stdout, stderr) = ClaudeScoped();

        exit.ShouldBe(0, stderr);
        File.ReadAllBytes(SettingsPath).ShouldBe(first);
        PreToolUse().Count.ShouldBe(1);
        SettingsLines(stdout).ShouldBe(["wrote .claude/settings.json", Guard]);
    }

    [Theory]
    [InlineData("--workflow-id other")]
    [InlineData(null)]
    public void An_existing_scope_entry_of_any_shape_is_not_joined_by_another(string? arguments)
    {
        var command = arguments is null ? "./guard.sh hook pre-tool-use" : ScopeHook.WithArguments(arguments);
        var hooks = new JsonObject
        {
            ["PreToolUse"] = new JsonArray(new JsonObject { ["matcher"] = "Write|Edit", ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command }) }),
        };
        WriteSettings(new JsonObject { ["hooks"] = hooks.DeepClone() }.ToJsonString());

        var (exit, stdout, stderr) = ClaudeScoped();

        exit.ShouldBe(0, stderr);
        JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(SettingsPath))!["hooks"], hooks).ShouldBeTrue();
        stdout.ShouldNotContain("installed the file-scope hook");
    }

    [Fact]
    public void Settings_local_json_untouched()
    {
        WriteSettings(OldScopeSettings, "settings.local.json");

        var (exit, stdout, stderr) = ClaudeScoped();

        exit.ShouldBe(0, stderr);
        File.ReadAllText(Path.Combine(_dir, ".claude", "settings.local.json")).ShouldBe(OldScopeSettings);
        stdout.ShouldNotContain("settings.local.json");
    }

    [Theory]
    [InlineData(".claude/settings.json", "{ \"hooks\": aw hook pre-tool-use")]
    [InlineData(".claude/settings.json", "[]")]
    [InlineData(".claude/settings.json", "\"x\"")]
    [InlineData(".claude/settings.json", "null")]
    [InlineData(".claude/settings.json", "")]
    [InlineData(".claude/settings.json", """{"hooks":[]}""")]
    [InlineData(".claude/settings.json", """{"hooks":"x"}""")]
    [InlineData(".claude/settings.json", """{"hooks":{"PreToolUse":{}}}""")]
    [InlineData(".mcp.json", "{ not json")]
    [InlineData(".mcp.json", "[]")]
    [InlineData(".vscode/mcp.json", "{ not json")]
    [InlineData(".vscode/tasks.json", "{ not json")]
    public void A_client_file_setup_cannot_merge_into_stops_it_with_nothing_written(string file, string content)
    {
        WriteSettings(OldScopeSettings);
        var bad = Path.GetFullPath(file, _dir);
        Directory.CreateDirectory(Path.GetDirectoryName(bad)!);
        File.WriteAllText(bad, content);
        var workflow = ScopedWorkflow();
        var before = Tree();

        var (exit, _, stderr) = Run("--client", "claude,vscode", "--workflow", workflow);

        exit.ShouldBe(1);
        stderr.ShouldStartWith($"setup: {bad}");
        stderr.TrimEnd().ShouldEndWith("Nothing written.");
        Tree().ShouldBe(before);
        Directory.GetFileSystemEntries(_keys).ShouldBeEmpty();
    }

    [Fact]
    public void Default_setup_installs_no_scope_hook_because_the_kanban_workflow_has_no_file_scope()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", _keys], new EmbeddedSetupAssets(), ClientProfile.Embedded(), stdout, stderr, null, _bin, passphrase: new FixedPassphrase());

        exit.ShouldBe(0, stderr.ToString());
        File.ReadAllText(Path.Combine(_dir, "workflows", "default.workflow.yaml")).ShouldNotContain("file-scope:");
        JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject().ContainsKey("hooks").ShouldBeFalse();
        SettingsLines(stdout.ToString()).ShouldBe(
            ["wrote .claude/settings.json", "guards: .claude/settings.json: none (the workflow declares no file scope, so no file-scope hook is installed)"]);
        stdout.ToString().ShouldNotContain(ScopeHook.RoleVariable);
    }

    [Fact]
    public void The_default_process_preset_declares_file_scope_and_gets_the_hook()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = SetupCommand.Run(["--client", "claude", "--preset", "default", "--dir", _dir, "--keys-dir", _keys], new EmbeddedSetupAssets(), ClientProfile.Embedded(), stdout, stderr, null, _bin, passphrase: new FixedPassphrase());

        exit.ShouldBe(0, stderr.ToString());
        PreToolUse().Select(g => g!.ToJsonString()).ShouldBe([InstalledGroup()]);
        SettingsLines(stdout.ToString()).ShouldBe(["wrote .claude/settings.json", Installed, Guard]);
    }

    [Fact]
    public void A_rerun_after_the_project_moved_points_the_hook_at_this_local_env()
    {
        ClaudeScoped().Exit.ShouldBe(0);
        var current = File.ReadAllText(SettingsPath);
        var stale = current.Replace(_dir.Replace('\\', '/'), "/old/place", StringComparison.Ordinal);
        stale.ShouldNotBe(current);
        File.WriteAllText(SettingsPath, stale);

        var (exit, stdout, stderr) = ClaudeScoped();

        exit.ShouldBe(0, stderr);
        File.ReadAllText(SettingsPath).ShouldBe(current);
        SettingsLines(stdout).ShouldBe(["wrote .claude/settings.json", $".claude/settings.json: refreshed the --env-file of the file-scope hook (PreToolUse matcher '{Matcher}')", Guard]);
    }

    [Fact]
    public void A_rerun_keeps_an_env_file_that_uses_a_shell_variable()
    {
        var command = ScopeHook.WithArguments("--env-file \"${CLAUDE_PROJECT_DIR}/.agentworkflow/local.env\"");
        var before = new JsonObject
        {
            ["hooks"] = new JsonObject
            {
                ["PreToolUse"] = new JsonArray(new JsonObject { ["matcher"] = "Write", ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command, ["timeout"] = 30 }) }),
            },
        };
        WriteSettings(before.ToJsonString());

        var (exit, stdout, stderr) = ClaudeScoped();

        exit.ShouldBe(0, stderr);
        PreToolUse()[0]!["hooks"]![0]!["command"]!.GetValue<string>().ShouldBe(command);
        stdout.ShouldNotContain("refreshed");
    }

    [Fact]
    public void An_existing_scope_hook_is_listed_and_kept_when_the_workflow_has_no_file_scope()
    {
        WriteSettings(OldScopeSettings);

        var (exit, stdout, stderr) = Claude();

        exit.ShouldBe(0, stderr);
        stdout.ShouldNotContain("refreshed");
        SettingsLines(stdout)[^1].ShouldBe(EditGuard);
    }

    [Fact]
    public void A_duplicate_key_in_a_client_file_stops_setup_before_anything_is_written()
    {
        File.WriteAllText(Path.Combine(_dir, ".mcp.json"), """{"mcpServers":{},"mcpServers":{}}""");
        var before = Tree();

        var (exit, _, stderr) = Claude();

        exit.ShouldBe(1);
        stderr.ShouldStartWith($"setup: {Path.Combine(_dir, ".mcp.json")}");
        stderr.TrimEnd().ShouldEndWith("Nothing written.");
        Tree().ShouldBe(before);
        Directory.GetFileSystemEntries(_keys).ShouldBeEmpty();
    }

    [Fact]
    public void A_nested_duplicate_key_stops_setup_too()
    {
        WriteSettings("""{"permissions":{"deny":[],"deny":[]}}""");
        var before = Tree();

        var (exit, _, _) = Claude();

        exit.ShouldBe(1);
        Tree().ShouldBe(before);
    }

    [Fact]
    public void A_wrong_shape_hooks_value_does_not_stop_a_setup_that_installs_no_hook()
    {
        WriteSettings("""{"hooks":[]}""");

        var (exit, _, stderr) = Claude();

        exit.ShouldBe(0, stderr);
        File.ReadAllText(SettingsPath).ShouldContain("\"hooks\": []");
    }

    private List<string> Tree() =>
        [.. Directory.GetFileSystemEntries(_dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(p => File.Exists(p) ? $"{p}={Convert.ToHexString(File.ReadAllBytes(p))}" : p)];

    // A `.bat` passes the PATHEXT check and is invisible to Git Bash.
    private void LeaveOnly(string name)
    {
        File.Delete(Directory.GetFiles(_bin).Single());
        File.WriteAllText(Path.Combine(_bin, name), "");
    }

    [Fact]
    public void Windows_setup_refuses_when_hook_shell_cannot_resolve_aw_and_writes_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows resolves a name through PATHEXT.");
        LeaveOnly("aw.bat");
        WriteSettings(OldScopeSettings);

        var (exit, _, stderr) = Claude();

        exit.ShouldBe(1);
        stderr.ShouldContain("no `aw`, `aw.exe` or `aw.cmd` in a PATH folder");
        stderr.ShouldContain("Add the dotnet tools folder holding `aw.cmd`");
        File.ReadAllText(SettingsPath).ShouldBe(OldScopeSettings);
        Directory.GetFileSystemEntries(_dir, "*", SearchOption.AllDirectories).ShouldBe([Path.GetDirectoryName(SettingsPath)!, SettingsPath], ignoreOrder: true);
        Directory.GetFileSystemEntries(_keys).ShouldBeEmpty();
    }

    [Fact]
    public void Windows_setup_passes_with_aw_cmd_only()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only a Windows tool install writes aw.cmd.");
        LeaveOnly("aw.cmd");

        var (exit, _, stderr) = Claude();

        exit.ShouldBe(0, stderr);
    }

    [Fact]
    public void Non_windows_check_unchanged()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows finds aw.cmd through PATHEXT.");
        LeaveOnly("aw.cmd");

        var (exit, _, stderr) = Claude();

        exit.ShouldBe(1);
        stderr.ShouldStartWith("setup: `aw` is not on PATH.");
    }

    private (int Exit, string Out, string Err) Claude(params string[] args) => Run(["--client", "claude", .. args]);

    // A workflow whose `story` type has a file-scope part, so setup installs the file-scope hook.
    private string ScopedWorkflow()
    {
        var path = Path.Combine(_dir, "scoped.workflow.yaml");
        File.WriteAllText(path, "types:\n  story:\n    file-scope: scope\n");
        return path;
    }

    private (int Exit, string Out, string Err) ClaudeScoped(params string[] args) => Claude(["--workflow", ScopedWorkflow(), .. args]);

    private (int Exit, string Out, string Err) Run(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = SetupCommand.Run([.. args, "--dir", _dir, "--keys-dir", _keys], new FakeAssets(), ClientProfile.Embedded(), stdout, stderr, null, _bin, passphrase: new FixedPassphrase());
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private sealed class FakeAssets : ISetupAssets
    {
        public IReadOnlyDictionary<string, string> Docs { get; } = new Dictionary<string, string> { ["agent-block.md"] = "BLOCK", ["guide.md"] = "GUIDE" };

        public IReadOnlyDictionary<string, string> Skills { get; } = new Dictionary<string, string> { ["author-workflow/SKILL.md"] = "read ${CLAUDE_PLUGIN_ROOT}/docs/guide.md" };
    }

    // A person at the console typing the same passphrase every time.
    private sealed class FixedPassphrase : IPassphraseSource
    {
        public AgentWorkflow.Core.Contracts.Outcome<char[]> Read(string prompt) => AgentWorkflow.Core.Contracts.Outcome.Ok("unit-test passphrase".ToCharArray());
    }

    private int RunWith(string[] extra, StringWriter stdout, StringWriter stderr, IPassphraseSource? passphrase = null) =>
        SetupCommand.Run(["--client", "claude", "--dir", _dir, "--keys-dir", _keys, "--key-name", "k1", .. extra], new FakeAssets(), ClientProfile.Embedded(), stdout, stderr, null, _bin, passphrase: passphrase ?? new FixedPassphrase());

    private string KeyPath => Path.Combine(_keys, "k1.private.pem");

    [Fact]
    public void TC_M5_agents_in_the_same_account_get_a_warning_naming_the_key_even_when_it_is_encrypted()
    {
        var stderr = new StringWriter();

        var exit = RunWith([], new StringWriter(), stderr);

        exit.ShouldBe(0, stderr.ToString());
        stderr.ToString().ShouldContain("same OS account");
        stderr.ToString().ShouldContain(KeyPath);
    }

    [Fact]
    public void TC_M5_a_declared_sandbox_silences_only_the_same_account_warning()
    {
        var stderr = new StringWriter();

        var exit = RunWith(["--Run:Isolation", "sandbox"], new StringWriter(), stderr);

        exit.ShouldBe(0, stderr.ToString());
        stderr.ToString().ShouldNotContain("same OS account");
        stderr.ToString().ShouldNotContain("WARNING: Private key");
    }

    [Fact]
    public void TC_M5_an_unknown_isolation_value_fails_naming_the_setting()
    {
        var stderr = new StringWriter();

        var exit = RunWith(["--Run:Isolation", "moat"], new StringWriter(), stderr);

        exit.ShouldBe(1);
        stderr.ToString().ShouldContain("Run:Isolation");
        File.Exists(KeyPath).ShouldBeFalse();
    }

    [Fact]
    public void TC_M4_a_plaintext_key_is_refused_with_the_fix_and_the_flag_encrypts_it_in_place()
    {
        SigningKeys.Ensure(_keys, "k1");
        var publicBefore = File.ReadAllText(Path.Combine(_keys, "k1.public.pem"));
        var refused = new StringWriter();

        var exit = RunWith([], new StringWriter(), refused);

        exit.ShouldBe(1);
        refused.ToString().ShouldContain(KeyPath);
        refused.ToString().ShouldContain("--encrypt-key");

        var stdout = new StringWriter();
        var migrated = RunWith(["--encrypt-key"], stdout, new StringWriter());

        migrated.ShouldBe(0);
        stdout.ToString().ShouldContain("encrypted the private key");
        File.ReadAllText(KeyPath).ShouldStartWith("-----BEGIN ENCRYPTED PRIVATE KEY-----");
        File.ReadAllText(Path.Combine(_keys, "k1.public.pem")).ShouldBe(publicBefore);
    }

    [Fact]
    public void TC_M8_the_headless_source_warning_is_printed_once_and_a_sandbox_does_not_silence_it()
    {
        var variable = "AW_TEST_SETUP_PASS_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "unit-test passphrase");
        try
        {
            var stderr = new StringWriter();

            var exit = RunWith(["--Run:Isolation", "sandbox", "--Session:Passphrase:From", "env", "--Session:Passphrase:Env", variable], new StringWriter(), stderr, new NoConsole());

            exit.ShouldBe(0, stderr.ToString());
            var text = stderr.ToString();
            text.ShouldContain("unattended signing key passphrase source 'env' is enabled");
            text.Split("unattended signing key passphrase source").Length.ShouldBe(2);
            text.ShouldNotContain("same OS account");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void TC_M2_without_a_console_and_without_the_opt_in_setup_writes_nothing_and_names_the_setting()
    {
        var stderr = new StringWriter();

        var exit = RunWith([], new StringWriter(), stderr, PassphraseSources.From(new PassphraseOptions(), new ConsolePassphrase(() => false), _ => { }, "Session").Value!);

        exit.ShouldBe(1);
        File.Exists(KeyPath).ShouldBeFalse();
        stderr.ToString().ShouldContain("Session:Passphrase:From");
    }

    // A console source that is never used: the opt-in source must not fall back to it.
    private sealed class NoConsole : IPassphraseSource
    {
        public AgentWorkflow.Core.Contracts.Outcome<char[]> Read(string prompt) => AgentWorkflow.Core.Contracts.Outcome<char[]>.Fail("no-console", "no tty");
    }
}

// Sets a process-wide variable, so it runs alone.
[Collection(Name)]
public sealed class SetupCatalogEnvironmentTests : IDisposable
{
    internal const string Name = "setup-catalog-environment";
    private const string Variable = "Commands__Path";

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-setup-env").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void A_catalog_named_by_the_environment_wins_over_the_starter()
    {
        var project = Directory.CreateDirectory(Path.Combine(_dir, "project")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        File.WriteAllText(Path.Combine(bin, OperatingSystem.IsWindows() ? "aw.exe" : "aw"), "");
        var previous = Environment.GetEnvironmentVariable(Variable);
        Environment.SetEnvironmentVariable(Variable, Path.Combine(_dir, "mine.yaml"));
        try
        {
            var stderr = new StringWriter();

            var exit = SetupCommand.Run(["--client", "claude", "--dir", project, "--keys-dir", Path.Combine(_dir, "keys")], new EmbeddedSetupAssets(), ClientProfile.Embedded(), new StringWriter(), stderr, null, bin, passphrase: new Passphrase());

            exit.ShouldBe(0, stderr.ToString());
            File.Exists(Path.Combine(project, "workflows", "commands.yaml")).ShouldBeFalse();
            AgentWorkflow.Application.EnvFile.Read(Path.Combine(project, ".agentworkflow", "local.env")).Select(kv => kv.Key).ShouldNotContain(Variable);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, previous);
        }
    }

    private sealed class Passphrase : IPassphraseSource
    {
        public AgentWorkflow.Core.Contracts.Outcome<char[]> Read(string prompt) => AgentWorkflow.Core.Contracts.Outcome.Ok("unit-test passphrase".ToCharArray());
    }
}

[CollectionDefinition(SetupCatalogEnvironmentTests.Name, DisableParallelization = true)]
public sealed class SetupCatalogEnvironmentCollection;
