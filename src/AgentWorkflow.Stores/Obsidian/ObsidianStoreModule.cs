using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.Obsidian;

/// <summary>The Obsidian store's settings, validation and construction. Defaults here are the single source for <see cref="ObsidianStoreOptions"/>.</summary>
/// <param name="decorate">Wraps the CLI runner, e.g. for tracing; null leaves it plain.</param>
/// <param name="gateWaited">Told how long a call waited on the CLI gate.</param>
public sealed class ObsidianStoreModule(Func<IObsidianRunner, IObsidianRunner>? decorate = null, Action<TimeSpan>? gateWaited = null) : IStoreModule
{
    public const string FolderName = "Folder";
    public const string CommandName = "Command";
    public const string VaultName = "Vault";
    public const string ListBatchSizeName = "ListBatchSize";
    public const string TimeoutSecondsName = "TimeoutSeconds";
    public const string TraceEvalDirName = "TraceEvalDir";
    public const string ScriptDirName = "ScriptDir";

    public const string DefaultFolder = "work-items";
    public const string DefaultCommand = "obsidian";
    public const int MaxNoteBytes = 256 * 1024;
    public const int DefaultListBatchSize = 100;
    public const int DefaultTimeoutSeconds = 30;

    private const string SectionName = "Store:Obsidian";

    /// <summary>Owner-only folder for the loader file of a long script; the Obsidian app must be able to read it.</summary>
    public static string DefaultScriptDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agentworkflow", "obsidian-eval");

    public string Kind => "obsidian";

    public string Section => SectionName;

    public IReadOnlyList<StoreSetting> Settings { get; } =
    [
        new(FolderName, DefaultFolder, "Vault folder holding the item notes.", SettingChecks.RelativeFolder($"{SectionName}:{FolderName}", allowEmpty: false), Required: true),
        new(CommandName, DefaultCommand, "Obsidian console CLI command; must resolve on PATH.", SettingChecks.NotBlank($"{SectionName}:{CommandName}"), Required: true),
        new(VaultName, null, "Vault name passed to the CLI; unset uses the active vault."),
        new(ListBatchSizeName, DefaultListBatchSize.ToString(), "Notes read per page when listing.", SettingChecks.PositiveInteger($"{SectionName}:{ListBatchSizeName}"), Required: true),
        new(TimeoutSecondsName, DefaultTimeoutSeconds.ToString(), "Seconds one CLI process may run.", SettingChecks.PositiveInteger($"{SectionName}:{TimeoutSecondsName}"), Required: true),
        new(TraceEvalDirName, null, "Folder that receives each eval script for debugging; unset writes none."),
        new(ScriptDirName, null, "Folder for the loader file of a long script; unset uses ~/.agentworkflow/obsidian-eval. Must be an absolute path the Obsidian app can read.", RootedPath($"{SectionName}:{ScriptDirName}")),
    ];

    public Outcome<OpenedStore> Open(IReadOnlyDictionary<string, string> values)
    {
        var problems = SettingChecks.Validate(this, values);
        if (problems.Count > 0) return Outcome.Fail<OpenedStore>(problems);
        var options = OptionsFrom(values);
        var runner = new ObsidianCliRunner(options) { OnGateWait = gateWaited };
        IObsidianRunner used = decorate is null ? runner : decorate(runner);
        var store = ObsidianStore.OverCli(used, options);
        var result = Outcome.Ok(new OpenedStore(store, store, null));
        return result;
    }

    public Outcome<IReadOnlyList<Violation>> LayoutWarnings(IReadOnlyDictionary<string, string> values, PartLayout layout)
    {
        var planned = ObsidianLayout.Plan(layout);
        return planned.IsOk ? Outcome.Ok(planned.Value.Warnings) : Outcome.Fail<IReadOnlyList<Violation>>(planned.Violation!);
    }

    /// <summary>The options for values already checked by <see cref="SettingChecks.Validate"/>.</summary>
    public ObsidianStoreOptions OptionsFrom(IReadOnlyDictionary<string, string> values)
    {
        string Get(string name) => SettingChecks.ValueOf(values, Settings.Single(s => s.Name == name))!;
        string? Optional(string name) => SettingChecks.ValueOf(values, Settings.Single(s => s.Name == name)) is { } v && !string.IsNullOrWhiteSpace(v) ? v : null;
        var options = new ObsidianStoreOptions(
            Get(FolderName),
            Get(CommandName),
            Optional(VaultName),
            int.Parse(Get(ListBatchSizeName)),
            int.Parse(Get(TimeoutSecondsName)),
            Optional(TraceEvalDirName),
            Optional(ScriptDirName));
        return options;
    }

    private static Func<string, string?> RootedPath(string key) =>
        value => string.IsNullOrWhiteSpace(value) || Path.IsPathFullyQualified(value) ? null : $"{key} must be an absolute path, not '{value}'.";
}
