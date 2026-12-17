using Shouldly;

namespace AgentWorkflow.Stores.Tests;

public sealed class StoreModuleTests
{
    private static readonly ObsidianStoreModule Obsidian = new();

    private static Dictionary<string, string> With(string name, string value) => new() { [name] = value };

    [Fact]
    public void Obsidian_declares_every_setting_it_reads() =>
        Obsidian.Settings.Select(s => s.Name).ShouldBe(["Folder", "Command", "Vault", "ListBatchSize", "TimeoutSeconds", "TraceEvalDir", "ScriptDir"]);

    [Fact]
    public void Every_setting_has_a_description_and_a_default_or_is_optional_or_required()
    {
        foreach (var module in new IStoreModule[] { Obsidian, new FileStoreModule() })
        {
            module.Settings.ShouldAllBe(s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.Description));
            module.Section.ShouldStartWith("Store:");
        }
    }

    [Fact]
    public void Options_defaults_come_from_the_module_constants()
    {
        var options = new ObsidianStoreOptions();
        options.Folder.ShouldBe(ObsidianStoreModule.DefaultFolder);
        options.Command.ShouldBe(ObsidianStoreModule.DefaultCommand);
        options.ListBatchSize.ShouldBe(ObsidianStoreModule.DefaultListBatchSize);
        options.TimeoutSeconds.ShouldBe(ObsidianStoreModule.DefaultTimeoutSeconds);
        Obsidian.OptionsFrom(new Dictionary<string, string>()).ShouldBe(options);
    }

    [Fact]
    public void Empty_values_open_obsidian_with_the_defaults() =>
        Obsidian.Open(new Dictionary<string, string>()).IsOk.ShouldBeTrue();

    [Theory]
    [InlineData("C:\\x")]
    [InlineData("/x")]
    [InlineData("\\x")]
    [InlineData("a|b")]
    [InlineData("a<b")]
    [InlineData("a\0b")]
    [InlineData("../x")]
    public void Bad_folder_fails_naming_the_key(string folder)
    {
        var result = Obsidian.Open(With("Folder", folder));
        result.IsOk.ShouldBeFalse();
        result.Violation!.Message.ShouldContain("Store:Obsidian:Folder");
    }

    [Theory]
    [InlineData("ListBatchSize")]
    [InlineData("TimeoutSeconds")]
    public void Bad_numbers_fail_naming_the_key(string name)
    {
        foreach (var bad in new[] { "abc", "0", "-1" })
        {
            var result = Obsidian.Open(With(name, bad));
            result.IsOk.ShouldBeFalse();
            result.Violation!.Message.ShouldContain($"Store:Obsidian:{name}");
        }
    }

    [Theory]
    [InlineData("evals")]
    [InlineData("~/x")]
    [InlineData("C:evals")]
    [InlineData("\\evals")]
    public void Relative_script_dir_fails_naming_the_key(string dir)
    {
        var result = Obsidian.Open(With("ScriptDir", dir));

        result.IsOk.ShouldBeFalse();
        result.Violation!.Message.ShouldContain("Store:Obsidian:ScriptDir must be an absolute path");
    }

    [Fact]
    public void Absolute_script_dir_binds_to_the_options()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aw-evals-bind");

        Obsidian.Open(With("ScriptDir", dir)).IsOk.ShouldBeTrue();
        Obsidian.OptionsFrom(With("ScriptDir", dir)).ScriptDir.ShouldBe(dir);
    }

    [Fact]
    public void Blank_command_fails_naming_the_key() =>
        Obsidian.Open(With("Command", " ")).Violation!.Message.ShouldContain("Store:Obsidian:Command");

    [Fact]
    public void File_store_requires_a_root()
    {
        var result = new FileStoreModule().Open(new Dictionary<string, string>());
        result.Violation!.Message.ShouldContain("Store:File:Root");
    }

    [Fact]
    public void File_store_rejects_relative_and_missing_roots()
    {
        var file = new FileStoreModule();
        file.Open(With("Root", "rel")).Violation!.Message.ShouldContain("absolute");
        file.Open(With("Root", Path.Combine(Path.GetTempPath(), "aw-missing-" + Guid.NewGuid().ToString("N")))).Violation!.Message.ShouldContain("does not exist");
    }

    [Fact]
    public void File_store_opens_and_defaults_the_plan_log_under_root()
    {
        var root = Path.Combine(Path.GetTempPath(), "aw-mod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var opened = new FileStoreModule().Open(With("Root", root));
            opened.IsOk.ShouldBeTrue(opened.Violation?.Message);
            opened.Value!.PlanLogDefault.ShouldBe(Path.Combine(root, ".agentworkflow", "plans"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void File_store_rejects_escaping_folders()
    {
        var root = Path.GetTempPath();
        var file = new FileStoreModule();
        file.Open(new Dictionary<string, string> { ["Root"] = root, ["NotesFolder"] = "../x" }).Violation!.Message.ShouldContain("Store:File:NotesFolder");
        file.Open(new Dictionary<string, string> { ["Root"] = root, ["TempFolder"] = "" }).Violation!.Message.ShouldContain("Store:File:TempFolder");
    }

    [Fact]
    public void Core_contract_names_no_store()
    {
        var root = AppContext.BaseDirectory;
        var dir = new DirectoryInfo(root);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "AgentWorkflow.Core", "Contracts", "StoreModule.cs"))) dir = dir.Parent;
        dir.ShouldNotBeNull();
        var text = File.ReadAllText(Path.Combine(dir.FullName, "src", "AgentWorkflow.Core", "Contracts", "StoreModule.cs"));
        text.ShouldNotContain("Obsidian");
        text.ShouldNotContain("AgentWorkflow.Stores");
        text.ShouldNotContain("File");
    }
}
