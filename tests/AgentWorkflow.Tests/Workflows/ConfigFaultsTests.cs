using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Application;
using Shouldly;

namespace AgentWorkflow.Tests.Workflows;

// The fault and warning messages for bad configuration name keys, paths and versions, never a configured value.
public sealed class ConfigFaultsTests
{
    private static readonly PackageVersion Running = new(0, 1, 5, "0.1.5");
    private static readonly Rename Folder = new("Obsidian:Folder", "Store:Obsidian:Folder", new PackageVersion(0, 1, 0, "0.1.0"));

    [Fact]
    public void A_definition_fault_names_the_failure_workflow_path_running_version_and_a_newer_package()
    {
        var load = new Violation("unsupported", "types.task.states.todo.zzz: unknown key");

        var fault = ConfigFaults.Definition(load, "default", "flows/default.yaml", Running);

        fault.Code.ShouldBe(ConfigFaults.Code);
        fault.Message.ShouldContain("types.task.states.todo.zzz: unknown key");
        fault.Message.ShouldContain("default");
        fault.Message.ShouldContain("flows/default.yaml");
        fault.Message.ShouldContain("Running 0.1.5");
        fault.Message.ShouldContain("a newer package may be needed");
    }

    [Fact]
    public void A_setting_fault_and_fallback_warning_name_the_key_and_default()
    {
        var fault = ConfigFaults.Setting("Store:Kind", "must be file or obsidian.", Running);
        var warning = ConfigFaults.FallbackWarning("Reporting:MaxItems", "must be a positive whole number.", "200");

        fault.Code.ShouldBe("config-invalid");
        fault.Message.ShouldContain("Store:Kind");
        fault.Message.ShouldContain("Running 0.1.5");
        warning.Code.ShouldBe("setting-fallback");
        warning.Message.ShouldContain("Reporting:MaxItems");
        warning.Message.ShouldContain("200");
    }

    [Fact]
    public void A_renamed_warning_matches_the_documented_text()
    {
        var warning = ConfigFaults.RenamedWarning(Folder, Running);

        warning.Code.ShouldBe("renamed");
        warning.Target.ShouldBe("Obsidian:Folder");
        warning.Message.ShouldBe("Obsidian:Folder was renamed to Store:Obsidian:Folder in 0.1.0; still read in 0.1.x, refused from the next minor. Running 0.1.5.");
    }

    [Fact]
    public void A_retired_name_is_a_fault_or_a_warning_when_a_default_is_used()
    {
        var running = new PackageVersion(0, 2, 0, "0.2.0");

        var fault = ConfigFaults.Retired(Folder, running, defaultUsed: false);
        var warning = ConfigFaults.Retired(Folder, running, defaultUsed: true);

        fault.Code.ShouldBe("config-invalid");
        fault.Message.ShouldBe("Obsidian:Folder was renamed to Store:Obsidian:Folder in 0.1.0 and is no longer read. Running 0.2.0. Set Store:Obsidian:Folder.");
        warning.Code.ShouldBe("renamed");
        warning.Message.ShouldBe("Obsidian:Folder was renamed to Store:Obsidian:Folder in 0.1.0 and is no longer read; default used. Running 0.2.0.");
    }

    // A builder that takes a configured value fails here: only these string parameters may exist.
    private static readonly string[] AllowedStrings = ["key", "problem", "path", "workflowId", "defaultUsed"];

    [Fact]
    public void No_builder_takes_a_configured_value()
    {
        var strings = typeof(ConfigFaults).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .SelectMany(m => m.GetParameters().Where(p => p.ParameterType == typeof(string)).Select(p => $"{m.Name}.{p.Name}"))
            .ToList();

        strings.ShouldNotBeEmpty();
        strings.Where(n => !AllowedStrings.Contains(n[(n.IndexOf('.') + 1)..], StringComparer.Ordinal)).ShouldBeEmpty();
    }
}
